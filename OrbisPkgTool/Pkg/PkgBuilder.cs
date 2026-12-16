using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using OrbisPkgTool.Crypto;
using OrbisPkgTool.Gp4;
using OrbisPkgTool.Pfs;
using OrbisPkgTool.Sfo;

namespace OrbisPkgTool.Pkg;

/// <summary>
/// PS4 PKG builder — two backends:
///   Build()  = pure C# assembler (no dependencies)
///   OrbisBuild() = generates GP4 and delegates to orbis-pub-cmd img_create
/// </summary>
public static class PkgBuilder
{
    public const string DefaultPasscode = "00000000000000000000000000000000";
    private const uint TableOffset = PfsFormat.PkgTableOffset;
    private const uint BodyOffset = PfsFormat.PkgBodyOffset;

    /// <summary>
    /// Builds a PKG from a GP4 project + source folder.
    /// Uses LibOrbisPkg's proven PFS builder + our own PKG header assembly.
    /// Pure C#, no orbis dependency.
    /// </summary>
    public static void Build(string gp4Path, string projectFolder, string outputPath,
        string passcode = DefaultPasscode)
        => Build(gp4Path, projectFolder, outputPath, new BuildOptions { Passcode = passcode });

    /// <summary>Builds a PKG with full options (PFSC mode, validation, progress, cancellation, manifest).</summary>
    public static void Build(string gp4Path, string projectFolder, string outputPath, BuildOptions options)
    {
        string passcode = options.Passcode;
        var project = Gp4Project.Parse(File.ReadAllText(gp4Path));

        if (options.CheckPlayGo && project.VolumeType != VolumeType.PkgPs4App)
            throw new NotSupportedException("PlayGo refresh supports base applications only.");
        if (options.PfscInput != null)
        {
            if (File.Exists(outputPath) || options.ManifestPath != null ||
                options.PfscProfile != null || options.PfscMode != PfscMode.Compressed)
                throw new ArgumentException("PFSC import requires a new output and no manifest or compression options.");
            var metadata = new List<(string Path, byte[] Data)>();
            AddMissingSc0FromFolder(projectFolder, metadata);
            if (metadata.GroupBy(x => ResolveSc0EntryId(x.Path)).Any(group => group.Count() > 1))
                throw new InvalidDataException("Duplicate Sc0 entry ID in the metadata directory.");
            var param = metadata.SingleOrDefault(x => x.Path == "param.sfo").Data
                ?? throw new InvalidDataException("Missing sce_sys/param.sfo.");
            var sfo = ParamSfo.Parse(param);
            if (project.ContentId.Length != 36 || sfo.GetString("CONTENT_ID") != project.ContentId ||
                sfo.GetString("TITLE_ID") != project.ContentId.Substring(7, 9) ||
                (project.TitleId.Length != 0 && sfo.GetString("TITLE_ID") != project.TitleId))
                throw new InvalidDataException("GP4 and param.sfo identifiers disagree.");
            BuildLarge(project, [], metadata, DeriveKeys(project.ContentId, passcode), passcode, outputPath, options);
            return;
        }

        // Separate Image0 (inner PFS) from Sc0 (PKG entries) based on source path.
        // Source files are collected as DISK-BACKED DESCRIPTORS (path + length)
        // — file contents are never preloaded, so a 30 GB game cannot exhaust
        // RAM before the build even starts (previously File.ReadAllBytes ran
        // for every file BEFORE the streaming-threshold decision).
        var pfsFiles = new List<PfsSourceFile>();
        var sc0Files = new List<(string Path, byte[] Data)>();
        long totalSize = 0;
        foreach (var f in project.Files)
        {
            if (f.TargPath == "sce_sys/param.sfo") continue;
            // Trailing-slash entries are EMPTY DIRECTORIES (from gp4gen) —
            // carry them into the PFS tree as dir-only entries.
            if (f.TargPath.EndsWith('/'))
            {
                pfsFiles.Add(new PfsSourceFile(f.TargPath, "", 0));
                continue;
            }
            string src = ResolveSource(projectFolder, f.OrigPath);
            if (!File.Exists(src))
                throw new FileNotFoundException(
                    $"Source file referenced by the GP4 is missing: '{f.TargPath}' (orig '{f.OrigPath}')", src);
            long len = new FileInfo(src).Length;
            totalSize += len;
            if (f.TargPath.StartsWith("sce_sys/", StringComparison.OrdinalIgnoreCase))
            {
                string rel = f.TargPath["sce_sys/".Length..];
                // Only files with a resolvable Sc0 entry ID become PKG entries;
                // everything else under sce_sys/ (e.g. about/right.sprx)
                // belongs in the inner PFS so no content is lost.
                if (ResolveSc0EntryId(rel) != 0)
                    sc0Files.Add((rel, File.ReadAllBytes(src)));
                else
                    pfsFiles.Add(new PfsSourceFile("sce_sys/" + rel, src, len));
            }
            else
            {
                string pfsPath = f.TargPath.StartsWith("Image0/", StringComparison.OrdinalIgnoreCase)
                    ? f.TargPath["Image0/".Length..] : f.TargPath;
                pfsFiles.Add(new PfsSourceFile(pfsPath, src, len));
            }
        }

        if (project.VolumeType == VolumeType.PkgPs4App &&
            !pfsFiles.Any(f => f.TargetPath.Equals("sce_sys/keystone", StringComparison.OrdinalIgnoreCase)))
        {
            byte[] keystone = PkgCrypto.CreateKeystone(passcode);
            pfsFiles.Add(new PfsSourceFile("sce_sys/keystone", "", keystone.Length) { Data = keystone });
        }

        // Directories under sce_sys/ that only have Sc0 files (trophy/,
        // changeinfo/, about/) must also exist in the inner PFS tree.
        // The writer creates dirs from file prefixes, so any file with
        // prefix "sce_sys/trophy/" creates the trophy dir. We inject
        // a synthetic empty file to force these dirs to exist.
        var needDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (sc0Path, _) in sc0Files)
        {
            int slash = sc0Path.LastIndexOf('/');
            // "app/" (patch playgo) exists ONLY in the Sc0 layer — the
            // original's PFS has no sce_sys/app directory.
            if (slash > 0 && !sc0Path.StartsWith("app/", StringComparison.OrdinalIgnoreCase))
                needDirs.Add("sce_sys/" + sc0Path[..slash]);
        }
        // Sony always ships sce_sys/about/ (right.sprx) — our restructure
        // deletes it because Sony regenerates it, so re-create the directory.
        if (project.VolumeType == VolumeType.PkgPs4App)
            needDirs.Add("sce_sys/about");
        foreach (var f in pfsFiles)
        {
            int slash = f.TargetPath.LastIndexOf('/');
            if (slash > 0)
                needDirs.Remove(f.TargetPath[..slash]);
        }
        foreach (var dir in needDirs)
        {
            // Trailing "/" marks an empty directory in the PFS tree
            // (no file entry is created — the dir must still exist).
            pfsFiles.Add(new PfsSourceFile(dir + "/", "", 0));
        }

        // Mirror orbis-pub-cmd: scan the filesystem sce_sys/ for extra files
        // that are NOT in the GP4 and add them as Sc0 entries. (Verified:
        // orbis adds icon0.dds/pic0.dds/pic1.dds/save_data.png this way.)
        AddMissingSc0FromFolder(projectFolder, sc0Files);

        var dk = DeriveKeys(project.ContentId, passcode);

        // PlayGo refresh shares the streaming assembler, including for small builds.
        // The decision now happens on FILE LENGTHS before any content is loaded.
        if (options.CheckPlayGo || totalSize > PfsFormat.StreamingThreshold)
        {
            BuildLarge(project, pfsFiles, sc0Files, dk, passcode, outputPath, options);
            return;
        }

        options.CancellationToken.ThrowIfCancellationRequested();

        // Small projects: the proven in-memory path (byte-identical output).
        var pfsBytes = pfsFiles
            .Select(s => (s.TargetPath, Data: s.Data ?? (s.TargetPath.EndsWith('/') ? [] : File.ReadAllBytes(s.SourcePath))))
            .ToList();
        var inner = PfsWriter.BuildInnerPfs(pfsBytes, 0, out var innerAlloc);
        var rawBlocks = BuildPolicyRawBlocks(innerAlloc, project, options, out int disabledCount);
        var pfsc = PFSCWriter.Build(inner,
            storeAllRaw: options.PfscMode != PfscMode.Compressed,
            rawBlocks: options.PfscMode == PfscMode.Compressed ? rawBlocks : null,
            workers: options.Workers);
        if (disabledCount > 0 && !options.Quiet)
            Console.Error.WriteLine($"[pfsc] {disabledCount} file(s) stored raw (pfs_compression=disable)");
        var outer = PfsWriter.BuildOuterPfs(pfsc, "pfs_image.dat", dk[1], Keys.FakeKeySeed, 0, out long outerDataStartMem);

        var pkg = Assemble(project, pfsBytes, outer, passcode, dk, inner.Length, sc0Files, outerDataStartMem);
        // Write to a temp file first, then atomically rename — a crash or
        // exception mid-write leaves the final path untouched rather than a
        // corrupt partial file.
        string tmpPath = outputPath + ".tmp";
        try
        {
            File.WriteAllBytes(tmpPath, pkg);
            File.Move(tmpPath, outputPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
        }
        if (options.Validate)
            PkgValidator.ValidatePkgFile(outputPath, passcode, tempDirectory: options.TempDirectory);
        if (options.ManifestPath != null)
            WriteManifest(options.ManifestPath, project, pfsBytes.Select(f => (f.TargetPath, (long)f.Data.Length)).ToList(),
                sc0Files, inner.Length, pfsc.Length, outer.Length,
                pkg.Length, dk, passcode, outputPath, options);
    }

    /// <summary>
    /// Resolves the per-file raw/compressed policy for a build from, in
    /// order: the explicit profile on <paramref name="options"/> (repacked
    /// packages), then the GP4 pfs_compression attribute (Sony's native
    /// mechanism — gengp4_app output). Files matched as "disable" get every
    /// allocated PFSC block stored raw; everything else compresses normally.
    /// Returns null when no file is disabled (no policy work to do).
    /// </summary>
    private static PFSCWriter.RawBlockSet? BuildPolicyRawBlocks(PfsBuildResult allocation,
        Gp4Project project, BuildOptions options, out int disabledCount)
    {
        disabledCount = 0;
        if (options.PfscMode != PfscMode.Compressed)
            return null; // Store mode: everything is stored raw anyway

        // 1. Explicit replay profile (path → policy), captured from the
        //    original package by PfscProfiler at repack time.
        IReadOnlyDictionary<string, PfscPolicy>? profile = options.PfscProfile;
        // 2. GP4 attribute (normalize: lowercase path → "enable"/"disable").
        var policy = new Dictionary<string, PfscPolicy>();
        foreach (var f in project.Files)
        {
            string key = PfscProfiler.NormalizeKey(f.TargPath);
            if (f.PfsCompression.Equals("disable", StringComparison.OrdinalIgnoreCase))
                policy[key] = PfscPolicy.Disable;
            else if (f.PfsCompression.Equals("enable", StringComparison.OrdinalIgnoreCase))
                policy[key] = PfscPolicy.Enable;
        }

        if (profile != null)
        {
            // Profile wins for the paths it covers (it captures the ORIGINAL's
            // effective behavior, which is what a replay must reproduce).
            foreach (var (key, p) in profile)
                policy[key] = p;
        }

        if (policy.Count == 0)
            return null;

        // Map onto the allocation manifest.
        var result = new PFSCWriter.RawBlockSet(allocation.BlockCount);
        foreach (var alloc in allocation.Files)
        {
            if (!policy.TryGetValue(PfscProfiler.NormalizeKey(alloc.Path), out var p) || p != PfscPolicy.Disable)
                continue;
            result.AddRange(alloc.StartBlock, alloc.BlockCount);
            disabledCount++;
        }
        return disabledCount > 0 ? result : null;
    }

    private static byte[][] DeriveKeys(string contentId, string passcode)
    {
        var dk = new byte[7][];
        for (uint i = 0; i < 7; i++) dk[i] = PkgCrypto.DeriveKey(contentId, passcode, i);
        return dk;
    }

    /// <summary>Streams the build through temp files for games whose inner PFS exceeds 2 GB.</summary>
    private static void BuildLarge(Gp4Project project, List<PfsSourceFile> pfsFiles,
        List<(string Path, byte[] Data)> sc0Files, byte[][] dk, string passcode, string outputPath,
        BuildOptions options)
    {
        var ct = options.CancellationToken;

        // Pre-flight disk-space estimate. Temp files (inner.pfs + inner.pfsc +
        // outer.pfs) live under options.TempDirectory (the caller's work
        // directory) or %TEMP% when unset, while the final PKG lands on the
        // output drive — when these are different drives, each must be checked
        // against its own requirement.
        //
        // The compressed copies are bounded by the caller's expected size
        // (typically the original PKG size) when known; otherwise the guard
        // falls back to the old worst case where each copy can equal the whole
        // uncompressed inner PFS.
        long estInner = pfsFiles.Sum(f => (f.Length + PfsFormat.BlockSize - 1) / PfsFormat.BlockSize * PfsFormat.BlockSize);
        long? expectedCompressed = options.PfscMode == PfscMode.Compressed
            ? options.ExpectedCompressedSize
            : null;
        long estCompressed = expectedCompressed.HasValue && expectedCompressed.Value > 0
            ? Math.Min(estInner, (long)(expectedCompressed.Value * 1.1))
            : estInner;
        // inner.pfs + inner.pfsc + outer.pfs (outer ≈ pfsc), plus 15% headroom
        // and 256 MB for headers/inodes. With no expected size this reduces to
        // the old 3.45x worst-case estimate.
        long requiredTemp = (long)((estInner + 2 * estCompressed) * 1.15) + 256L * 1024 * 1024;
        long requiredOutput = estCompressed + estInner / 4 + 256L * 1024 * 1024;
        using var imported = options.PfscInput == null ? null : File.OpenRead(options.PfscInput);
        long importedSize = 0;
        if (imported != null)
        {
            PkgValidator.ValidatePfsc(imported);
            imported.Position = 0;
            byte[] header = new byte[PFSCHeader.HeaderSize];
            imported.ReadExactly(header);
            importedSize = checked((long)PFSCHeader.Read(header).RoundedFileSize);
            imported.Position = 0;
            requiredOutput = checked(imported.Length + imported.Length / 10 + 256L * 1024 * 1024);
            requiredTemp = Math.Max(requiredOutput, importedSize);
        }
        string tempBase = string.IsNullOrWhiteSpace(options.TempDirectory)
            ? Path.GetTempPath()
            : options.TempDirectory;
        // A Unix path can be on a separate mount even when its path root is "/".
        static string Volume(string directory)
        {
            string full = Path.GetFullPath(directory);
            if (OperatingSystem.IsWindows()) return Path.GetPathRoot(full)!;
            string path = Path.TrimEndingDirectorySeparator(full) + "/";
            return DriveInfo.GetDrives().Select(d => d.Name)
                .Where(n => path.StartsWith(n.TrimEnd('/') + "/", StringComparison.Ordinal))
                .OrderByDescending(n => n.Length).FirstOrDefault() ?? "/";
        }
        string tempRoot = Volume(tempBase);
        string outRoot = Volume(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        if (!options.SkipDiskSpaceCheck)
        {
            if (string.Equals(tempRoot, outRoot, StringComparison.OrdinalIgnoreCase))
            {
                var drive = new DriveInfo(tempRoot);
                // Same volume: AssembleToFile writes the output .tmp while all
                // three streaming temp files still exist (they are deleted only
                // after the atomic move), so the peak is temp + output, not the
                // larger of the two.
                long peak = requiredTemp + requiredOutput;
                if (drive.AvailableFreeSpace < peak)
                    throw new InvalidOperationException(
                        $"Estimated disk requirement: {peak / 1e9:F1} GB (temp pipeline + output). " +
                        $"Available on {drive.Name}: {drive.AvailableFreeSpace / 1e9:F1} GB. Aborting before build.");
            }
            else
            {
                var tempDrive = new DriveInfo(tempRoot);
                if (tempDrive.AvailableFreeSpace < requiredTemp)
                    throw new InvalidOperationException(
                        $"Estimated temporary disk requirement: {requiredTemp / 1e9:F1} GB. " +
                        $"Available on {tempDrive.Name} (build temp: {tempBase}): {tempDrive.AvailableFreeSpace / 1e9:F1} GB. " +
                        "Aborting before build (choose a work/temp folder with more space).");
                var outDrive = new DriveInfo(outRoot);
                if (outDrive.AvailableFreeSpace < requiredOutput)
                    throw new InvalidOperationException(
                        $"Estimated output disk requirement: {requiredOutput / 1e9:F1} GB. " +
                        $"Available on {outDrive.Name}: {outDrive.AvailableFreeSpace / 1e9:F1} GB. Aborting before build.");
            }
        }

        string tmpDir = Path.Combine(tempBase, $"pkgbuild_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        string innerPath = Path.Combine(tmpDir, "inner.pfs");
        string pfscPath = Path.Combine(tmpDir, "inner.pfsc");
        string outerPath = Path.Combine(tmpDir, "outer.pfs");
        try
        {
            long innerSize = importedSize;
            if (imported == null)
            {
                // 1. Inner PFS → file
                PfsBuildResult innerAlloc;
                using (var innerFs = new FileStream(innerPath, FileMode.Create, FileAccess.ReadWrite))
                    innerAlloc = PfsWriter.BuildInnerPfsToStream(pfsFiles, 0, innerFs, ct,
                        (done, total) => options.Progress?.Invoke(BuildStage.InnerPfs, done, total));
                innerSize = new FileInfo(innerPath).Length;
                options.Progress?.Invoke(BuildStage.InnerPfs, innerSize, innerSize);

                // 2. PFSC → file (per-file compression policy applies here too)
                var rawBlocks = BuildPolicyRawBlocks(innerAlloc, project, options, out int disabledCount);
                if (disabledCount > 0 && !options.Quiet)
                    Console.Error.WriteLine($"[pfsc] {disabledCount} file(s) stored raw (pfs_compression=disable)");
                using (var innerIn = new FileStream(innerPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var pfscFs = new FileStream(pfscPath, FileMode.Create, FileAccess.ReadWrite))
                    PFSCWriter.BuildToStream(innerIn, pfscFs,
                        storeAllRaw: options.PfscMode != PfscMode.Compressed, ct,
                        (done, total) => options.Progress?.Invoke(BuildStage.Pfsc, done, total),
                        rawBlocks: options.PfscMode == PfscMode.Compressed ? rawBlocks : null,
                        workers: options.Workers);
            }

            // 3. Outer PFS → file (signing + XTS)
            long outerDataStart = 0;
            using (var generated = imported == null ? File.OpenRead(pfscPath) : null)
            using (var outerFs = new FileStream(outerPath, FileMode.Create, FileAccess.ReadWrite))
                PfsWriter.BuildOuterPfsToStream(imported ?? generated!, "pfs_image.dat", dk[1], Keys.FakeKeySeed, 0, outerFs,
                    out outerDataStart, ct,
                    (done, total) => options.Progress?.Invoke(BuildStage.OuterPfs, done, total));

            // 4. Assemble PKG → temp file, then atomically rename.
            //    A crash or exception leaves the final path untouched rather
            //    than a corrupt partial PKG.
            string tmpOutput = outputPath + $".{Guid.NewGuid():N}.tmp";
            try
            {
                AssembleToFile(project, pfsFiles, outerPath, passcode, dk, innerSize, sc0Files, tmpOutput, ct,
                    (done, total) => options.Progress?.Invoke(BuildStage.Assemble, done, total),
                    outerDataStart: outerDataStart, options: options);
                if (options.CheckPlayGo)
                {
                    if (imported != null) File.Delete(outerPath);
                    PkgValidator.ValidatePkgFile(tmpOutput, passcode, new ValidationOptions
                    {
                        CheckPlayGo = true, TempDirectory = options.TempDirectory
                    });
                    if (imported != null)
                    {
                        using var built = new PkgReader(tmpOutput, passcode);
                        using var packed = built.OpenRawPfscStream()
                            ?? throw new InvalidDataException("Missing PFSC after assembly.");
                        using var buffered = new BufferedStream(packed, 1024 * 1024);
                        imported.Position = 0;
                        if (imported.Length != packed.Length ||
                            !SHA256.HashData(imported).AsSpan().SequenceEqual(SHA256.HashData(buffered)))
                            throw new InvalidDataException("PFSC round-trip mismatch.");
                    }
                }
                ct.ThrowIfCancellationRequested();
                File.Move(tmpOutput, outputPath, overwrite: options.PfscInput == null);
            }
            finally
            {
                try { if (File.Exists(tmpOutput)) File.Delete(tmpOutput); } catch { }
            }

            if (options.Validate && !options.CheckPlayGo)
                PkgValidator.ValidatePkgFile(outputPath, passcode, tempDirectory: options.TempDirectory);
            if (options.ManifestPath != null)
            {
                long outerSize = new FileInfo(outerPath).Length;
                long pfscSize = new FileInfo(pfscPath).Length;
                WriteManifest(options.ManifestPath, project, pfsFiles.Select(f => (f.TargetPath, f.Length)).ToList(),
                    sc0Files, innerSize, pfscSize, outerSize,
                    new FileInfo(outputPath).Length, dk, passcode, outputPath, options);
            }
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    /// <summary>Writes the optional build manifest (build.json).</summary>
    private static void WriteManifest(string path, Gp4Project project, IReadOnlyList<(string Path, long Length)> pfsFiles,
        List<(string Path, byte[] Data)> sc0Files, long innerPfsSize, long pfscSize, long outerPfsSize,
        long pkgSize, byte[][] dk, string passcode, string outputPath, BuildOptions options)
    {
        int dirCount = pfsFiles.Select(f => f.Path.Contains('/') ? f.Path[..f.Path.LastIndexOf('/')] : "")
            .Where(d => d.Length > 0).Distinct().Count();
        int inodeCount = 3 + dirCount + pfsFiles.Count;
        int inodeBlocks = (int)((inodeCount * PfsFormat.D32InodeSize + PfsFormat.BlockSize - 1) / PfsFormat.BlockSize);
        int sc0Count = sc0Files.Count + 13; // fixed system entries + provided Sc0 files

        byte[] sha256;
        using (var sha = SHA256.Create())
        using (var fs = File.OpenRead(outputPath))
        {
            var buf = new byte[1 << 20];
            int n;
            while ((n = fs.Read(buf, 0, buf.Length)) > 0) sha.TransformBlock(buf, 0, n, null, 0);
            sha.TransformFinalBlock([], 0, 0);
            sha256 = sha.Hash!;
        }

        var manifest = new System.Text.Json.Nodes.JsonObject
        {
            ["tool"] = "OrbisPkgTool",
            ["version"] = typeof(PkgBuilder).Assembly.GetName().Version?.ToString() ?? "0.0.0",
            ["buildTimestamp"] = DateTime.UtcNow.ToString("o"),
            ["contentId"] = project.ContentId,
            ["titleId"] = project.TitleId,
            ["title"] = project.Title,
            ["packageType"] = project.VolumeType.ToString(),
            ["pfscMode"] = options.PfscMode.ToString(),
            ["fileCount"] = pfsFiles.Count,
            ["directoryCount"] = dirCount,
            ["innerPfsSize"] = innerPfsSize,
            ["pfscSize"] = pfscSize,
            ["outerPfsSize"] = outerPfsSize,
            ["pkgSize"] = pkgSize,
            ["inodeCount"] = inodeCount,
            ["inodeBlockCount"] = inodeBlocks,
            ["sc0EntryCount"] = sc0Count,
            ["sha256"] = Convert.ToHexString(sha256),
        };
        File.WriteAllText(path, manifest.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }

    private static void AssembleToFile(Gp4Project project, IReadOnlyList<PfsSourceFile> files,
        string outerPfsPath, string passcode, byte[][] dk, long innerPfsSize,
        List<(string Path, byte[] Data)>? sc0Files, string outputPath,
        System.Threading.CancellationToken ct = default, Action<long, long>? progress = null,
        long outerDataStart = 0, BuildOptions? options = null)
    {
        options ??= new BuildOptions();
        // Build the entry list + table in memory (entry data is small).
        var entries = BuildAssembleEntries(project, files, passcode, dk, innerPfsSize, sc0Files);
        entries = entries.OrderBy(e => e.Id).ToList();
        int count = entries.Count;

        // Name table
        var namesEntry = entries.First(e => e.Id == PkgEntryIds.EntryNames);
        var named = entries.Where(e => e.Name != null).ToList();
        var nameOffsets = new Dictionary<string, int> { [""] = 0 };
        using (var nb = new MemoryStream())
        {
            nb.WriteByte(0);
            int off = 1;
            foreach (var e in named)
            {
                nameOffsets[e.Name!] = off;
                nb.Write(Encoding.ASCII.GetBytes(e.Name!));
                nb.WriteByte(0);
                off += e.Name!.Length + 1;
            }
            namesEntry.Data = nb.ToArray();
        }
        namesEntry.DataSize = (uint)namesEntry.Data.Length;

        var digestsEntry = entries.First(e => e.Id == PkgEntryIds.Digests);
        digestsEntry.Data = new byte[count * 32];
        digestsEntry.DataSize = (uint)digestsEntry.Data.Length;

        uint nextOffset = PlaceEntries(entries);
        if (options.CheckPlayGo)
        {
            using var image = File.OpenRead(outerPfsPath);
            var map = entries.Single(e => e.Id == PkgEntryIds.PlaygoChunkDat);
            var sha = entries.Single(e => e.Id == PkgEntryIds.PlaygoChunkSha);
            // The SHA table contributes to its own aligned image offset.
            sha.Data = [];
            for (int pass = 0; ; pass++)
            {
                if (pass == 8) throw new InvalidDataException("PlayGo layout did not converge.");
                nextOffset = PlaceEntries(entries);
                long start = ImageStart(nextOffset);
                long size = checked(start + image.Length);
                int bytes = SingleChunkPlayGo.TableSize(size);
                if (sha.Data.Length != bytes)
                {
                    sha.Data = new byte[bytes];
                    continue;
                }
                SingleChunkPlayGo.CheckMap(map.Data, size, innerPfsSize, update: true);
                SingleChunkPlayGo.Process(image, start, image.Length, sha.Data, true, ct);
                break;
            }
        }

        var table = new byte[count * 32];
        for (int i = 0; i < count; i++)
        {
            var e = entries[i];
            uint flags1 = e.Id switch
            {
                PkgEntryIds.Digests => 0x40000000,
                PkgEntryIds.EntryKeys => 0x60000000,
                PkgEntryIds.ImageKey => 0xE0000000,
                PkgEntryIds.GeneralDigests => 0x60000000,
                PkgEntryIds.Metas => 0x60000000,
                PkgEntryIds.EntryNames => 0x40000000,
                _ => e.Encrypted ? 0x80000000u : 0u,
            };
            uint flags2 = e.Id switch
            {
                PkgEntryIds.ImageKey => 3u << 12,
                _ => e.Encrypted ? (uint)(e.KeyIndex << 12) : 0u,
            };
            WriteBe32(table, i * 32 + 0, e.Id);
            WriteBe32(table, i * 32 + 4, e.Name != null && nameOffsets.TryGetValue(e.Name, out var no) ? (uint)no : 0);
            WriteBe32(table, i * 32 + 8, flags1);
            WriteBe32(table, i * 32 + 12, flags2);
            WriteBe32(table, i * 32 + 16, e.DataOffset);
            WriteBe32(table, i * 32 + 20, e.Id == PkgEntryIds.Metas ? (uint)table.Length : e.DataSize);
        }

        var metasEntry = entries.First(e => e.Id == PkgEntryIds.Metas);
        metasEntry.Data = table;
        metasEntry.DataSize = (uint)table.Length;

        foreach (var e in entries)
        {
            if (e.Id == PkgEntryIds.ImageKey) continue;
            if (e.Encrypted)
            {
                var ivKey = EntryIvKey(table, entries.IndexOf(e), dk[e.KeyIndex]);
                // EncryptAesCbc returns the FULL padded ciphertext (16-aligned);
                // the table DataSize stays the LOGICAL size (see offset pass).
                e.Data = PkgCrypto.EncryptAesCbc(ivKey.Key, ivKey.Iv, e.Data, e.Data.Length);
            }
        }
        var imageKeyEntry = entries.First(e => e.Id == PkgEntryIds.ImageKey);
        byte[] rsaImageKey = PkgCrypto.RSA2048EncryptKey(PkgKeySet.Standard.FakeKeyset.Modulus, dk[1]);
        var imageIvKey = EntryIvKey(table, entries.IndexOf(imageKeyEntry), dk[3]);
        imageKeyEntry.Data = PkgCrypto.EncryptAesCbc(imageIvKey.Key, imageIvKey.Iv, rsaImageKey, 256);

        var digestBuf = digestsEntry.Data;
        for (int i = 1; i < count; i++)
        {
            var e = entries[i];
            long stored = e.Encrypted ? (e.DataSize + 15) & ~15L : e.DataSize;
            var padded = new byte[stored];
            Buffer.BlockCopy(e.Data, 0, padded, 0, Math.Min(e.Data.Length, padded.Length));
            byte[] hash = PkgCrypto.Sha256(padded);
            Buffer.BlockCopy(hash, 0, digestBuf, i * 32, 32);
        }

        long pfsOffset = ImageStart(nextOffset);
        long outerSize = new FileInfo(outerPfsPath).Length;
        long pkgSize = pfsOffset + outerSize;
        const long MinPkgSize = 0x100000;
        const long PkgAlign = 0x8000;
        if (pkgSize < MinPkgSize) pkgSize = MinPkgSize;
        if (pkgSize % PkgAlign != 0) pkgSize += PkgAlign - (pkgSize % PkgAlign);

        // Fail fast on structural invariants before writing anything.
        ValidateAssemblyInvariants(entries, pfsOffset, outerSize, pkgSize);

        using var pkg = new FileStream(outputPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
        pkg.SetLength(pkgSize);

        // Body entries
        foreach (var e in entries)
            if (e.Data.Length > 0)
            {
                pkg.Position = e.DataOffset;
                pkg.Write(e.Data, 0, e.Data.Length);
            }

        // Outer PFS — stream copy. Both PFS digests (hdr 0x440 = whole image,
        // hdr 0x460 = first 64 KiB) are folded into this single pass —
        // previously each digest re-opened and re-read the outer PFS file,
        // so a 25 GB game read its PFS image three times total.
        byte[] pfsImageDigest, pfsSignedDigest;
        using (var pfsSha = System.Security.Cryptography.SHA256.Create())
        using (var pfsHeadSha = System.Security.Cryptography.SHA256.Create())
        using (var outer = new FileStream(outerPfsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            pkg.Position = pfsOffset;
            var copyBuf = new byte[1 << 20];
            long copied = 0;
            long headRemaining = Math.Min(0x10000, outerSize);
            int cn;
            while ((cn = outer.Read(copyBuf, 0, copyBuf.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                pkg.Write(copyBuf, 0, cn);
                pfsSha.TransformBlock(copyBuf, 0, cn, null, 0);
                if (headRemaining > 0)
                {
                    int take = (int)Math.Min(cn, headRemaining);
                    pfsHeadSha.TransformBlock(copyBuf, 0, take, null, 0);
                    headRemaining -= take;
                }
                copied += cn;
                progress?.Invoke(copied, outerSize);
            }
            pfsSha.TransformFinalBlock([], 0, 0);
            pfsHeadSha.TransformFinalBlock([], 0, 0);
            pfsImageDigest = pfsSha.Hash!;
            pfsSignedDigest = pfsHeadSha.Hash!;
        }

        // Header (0x1000) + RSA signature (0x1000..0x1100) — the in-memory
        // buffer must cover BOTH, or the signature BlockCopy overflows.
        var hdr = new byte[0x1100];
        WriteBe32(hdr, 0x00, 0x7F434E54);
        WriteBe32(hdr, 0x04, 0x00000001);
        WriteBe32(hdr, 0x0C, 0x0000000F);
        WriteBe32(hdr, 0x10, (uint)count);
        WriteBe16(hdr, 0x14, 6);
        WriteBe16(hdr, 0x16, (ushort)count);
        WriteBe32(hdr, 0x18, TableOffset);
        WriteBe32(hdr, 0x1C, 0x800 + 0x100 + 0x180 + 2u * (uint)(count * 32));
        WriteBe64(hdr, 0x20, BodyOffset);
        WriteBe64(hdr, 0x28, (ulong)(pfsOffset - BodyOffset));
        var cid = Encoding.ASCII.GetBytes(project.ContentId);
        Buffer.BlockCopy(cid, 0, hdr, 0x40, Math.Min(cid.Length, 48));
        WriteBe32(hdr, 0x70, 0x0000000F);
        WriteBe32(hdr, 0x74, options.ContentTypeOverride ?? (uint)(project.VolumeType == VolumeType.PkgPs4Patch ? 0x1E : project.VolumeType == VolumeType.PkgPs4App ? 0x1A : 0x1B));
        WriteBe32(hdr, 0x78, options.ContentFlagsOverride ?? (project.VolumeType == VolumeType.PkgPs4Patch ? 0x48000000u : 0x0A000000u));
        // promote_size = pfs_image_offset — verified against original FPKGs
        // (Children of Morta 0xD00000, Digimon 0xB00000, Disgaea 0x80000,
        // Adventure Time 0x2780000 — always equals the PFS image offset).
        WriteBe32(hdr, 0x7C, (uint)pfsOffset);
        WriteBe32(hdr, 0x80, 0x20161020);
        WriteBe32(hdr, 0x84, 0x01738551);
        WriteBe32(hdr, 0x98, 0);
        WriteBe32(hdr, 0x9C, 1);
        WriteBe32(hdr, 0x400, 1);
        WriteBe32(hdr, 0x404, 1);
        WriteBe64(hdr, 0x408, 0x8000000000000000UL | 0x3CC);
        WriteBe64(hdr, 0x410, (ulong)pfsOffset);
        WriteBe64(hdr, 0x418, (ulong)outerSize);
        WriteBe64(hdr, 0x420, 0);
        WriteBe64(hdr, 0x428, (ulong)pkgSize);
        WriteBe64(hdr, 0x430, (ulong)pkgSize);
        WriteBe32(hdr, 0x438, 0x10000);
        // pfs_cache_size: shadPS4 reads cache*2 bytes from pfs_image_offset and
        // scans for the PFSC magic (GetPFSCOffset) within that window. It MUST
        // cover the pfs_image.dat data start PLUS enough of the PFSC for the
        // sector map and metadata scan, or a false PFSC magic at a lower block
        // is found / the scan reads zeros -> bad_alloc in shadPS4Plus.
        // Matches orbis: cache*2 = dataStart*0x10000 + ~5MB margin
        // (Age of Wonders: dataStart=40 -> cache=0x3B0000 = (40*0x10000+0x4E0000)/2).
        long cacheSz = Math.Max(0x140000, (outerDataStart * 0x10000 + 0x500000) / 2);
        WriteBe32(hdr, 0x43C, (uint)cacheSz);

        // sc_entries1_hash / sc_entries2_hash / digest_table_hash (in-memory)
        using (var ms = new MemoryStream())
        {
            foreach (var eid in new[] { PkgEntryIds.EntryKeys, PkgEntryIds.ImageKey, PkgEntryIds.GeneralDigests, PkgEntryIds.Metas, PkgEntryIds.Digests })
            {
                var e = entries.First(x => x.Id == eid);
                ms.Write(e.Data, 0, e.Data.Length);
            }
            Buffer.BlockCopy(PkgCrypto.Sha256(ms.ToArray()), 0, hdr, 0x100, 32);
        }
        using (var ms = new MemoryStream())
        {
            const int scCount = 6;
            foreach (var eid in new[] { PkgEntryIds.EntryKeys, PkgEntryIds.ImageKey, PkgEntryIds.GeneralDigests, PkgEntryIds.Metas })
            {
                var e = entries.First(x => x.Id == eid);
                int len = eid == PkgEntryIds.Metas ? scCount * 32 : e.Data.Length;
                ms.Write(e.Data, 0, len);
            }
            Buffer.BlockCopy(PkgCrypto.Sha256(ms.ToArray()), 0, hdr, 0x120, 32);
        }
        Buffer.BlockCopy(PkgCrypto.Sha256(digestsEntry.Data), 0, hdr, 0x140, 32);

        // body_digest: SHA256 of pkg[0x2000 .. pfsOffset) — the entries are
        // written in ID order, so re-read the region in byte order once (the
        // region is entry data only, typically a few hundred KB, and hot in
        // the OS file cache after the write pass).
        using (var sha = System.Security.Cryptography.SHA256.Create())
        {
            pkg.Position = BodyOffset;
            long bodyLen = pfsOffset - BodyOffset;
            var buf = new byte[1 << 20];
            long remaining = bodyLen;
            while (remaining > 0)
            {
                int n = pkg.Read(buf, 0, (int)Math.Min(buf.Length, remaining));
                if (n <= 0) break;
                sha.TransformBlock(buf, 0, n, null, 0);
                remaining -= n;
            }
            sha.TransformFinalBlock([], 0, 0);
            Buffer.BlockCopy(sha.Hash!, 0, hdr, 0x160, 32);
        }

        // pfs_image_digest / pfs_signed_digest: computed during the outer PFS
        // copy pass above (single read of the PFS image instead of three).
        Buffer.BlockCopy(pfsImageDigest, 0, hdr, 0x440, 32);
        Buffer.BlockCopy(pfsSignedDigest, 0, hdr, 0x460, 32);

        // Entry table + header (signature area still zero at this point)
        pkg.Position = TableOffset;
        pkg.Write(table, 0, table.Length);
        pkg.Position = 0;
        pkg.Write(hdr, 0, 0x1100);

        // Header digest + RSA signature
        var headerDigest = PkgCrypto.Sha256(hdr.AsSpan(0, 0xFE0).ToArray());
        Buffer.BlockCopy(headerDigest, 0, hdr, 0xFE0, 32);
        var headerSha = PkgCrypto.Sha256(hdr.AsSpan(0, 0x1000).ToArray());
        var signature = PkgCrypto.RSA2048EncryptKey(PkgKeySet.PkgPublicKeys[3], headerSha);
        Buffer.BlockCopy(signature, 0, hdr, 0x1000, 256);
        pkg.Position = 0;
        pkg.Write(hdr, 0, 0x1100);
    }

    /// <summary>
    /// Resolves a GP4 orig_path to a source file. gengp4_app writes absolute
    /// paths ("C:\...\Image0\CONTENT/x") while our gp4gen writes paths relative
    /// to the GP4. Path.Combine(folder, absolute) already yields the absolute
    /// path, so this handles both — but normalize separators first.
    /// </summary>
    private static string ResolveSource(string projectFolder, string origPath)
    {
        var norm = origPath.Replace('/', Path.DirectorySeparatorChar);
        var combined = Path.Combine(projectFolder, norm);
        // If origPath was absolute, Path.GetFullPath keeps it absolute.
        return Path.GetFullPath(combined);
    }

    /// <summary>
    /// Scans the filesystem sce_sys/ directory and adds any known Sc0 files
    /// that the GP4 did not list — mirroring orbis-pub-cmd, which adds
    /// icon0.dds/pic0.dds/pic1.dds/save_data.png etc. from disk. Without
    /// this the built PKG has fewer Sc0 entries than an orbis build.
    /// </summary>
    private static void AddMissingSc0FromFolder(string projectFolder, List<(string Path, byte[] Data)> sc0Files)
    {
        string sceSys = Path.Combine(projectFolder, "sce_sys");
        if (!Directory.Exists(sceSys)) return;

        var present = new HashSet<string>(sc0Files.Select(f => f.Path), StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(sceSys, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(sceSys, file).Replace('\\', '/');
            if (present.Contains(rel)) continue;
            // Only add files with a resolvable entry ID (param.sfo handled separately).
            if (ResolveSc0EntryId(rel) == 0) continue;
            sc0Files.Add((rel, File.ReadAllBytes(file)));
            present.Add(rel);
        }
    }

    /// <summary>
    /// Maps an sce_sys-relative Sc0 file name to its PKG entry ID.
    /// - Known names (icon0.png, nptitle.dat, ...) → known table.
    /// - changeinfo/changeinfo_XX.xml → 0x1260 + XX + 1 (Sony convention:
    ///   changeinfo.xml=0x1260, changeinfo_02.xml=0x1263, ...).
    /// - entry_XXXX.bin → carried-through unnamed entries (ID in the name).
    /// </summary>
    private static uint ResolveSc0EntryId(string name)
    {
        var known = PkgEntryNames.Known.FirstOrDefault(kv => kv.Value == name).Key;
        if (known != 0) return known;

        var ci = System.Text.RegularExpressions.Regex.Match(name,
            @"^changeinfo/changeinfo_(\d+)\.xml$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (ci.Success && int.TryParse(ci.Groups[1].Value, out int n) && n >= 1 && n <= 30)
            return 0x1260u + (uint)n + 1;

        var carried = System.Text.RegularExpressions.Regex.Match(name,
            @"^entry_([0-9A-Fa-f]{4})\.bin$");
        if (carried.Success)
            return Convert.ToUInt32(carried.Groups[1].Value, 16);

        return 0;
    }

    /// <summary>
    /// Fail-fast compatibility invariants, checked before any output is written.
    /// Every rule here is an orbis-pub-cmd 3.87 requirement (see PfsFormat.cs).
    /// </summary>
    private static void ValidateAssemblyInvariants(List<BuildEntry> entries, long pfsOffset, long outerSize, long pkgSize)
    {
        if (pfsOffset % PfsFormat.PfsImageAlignment != 0)
            throw new InvalidOperationException(
                $"pfs_image_offset 0x{pfsOffset:X} is not {PfsFormat.PfsImageAlignment:X}-aligned");
        if (pfsOffset + outerSize > pkgSize)
            throw new InvalidOperationException("PFS image range exceeds package size");

        var ids = new HashSet<uint>();
        foreach (var e in entries)
        {
            if (!ids.Add(e.Id))
                throw new InvalidOperationException($"Duplicate entry ID 0x{e.Id:X8} in entry table");
            // Encrypted entries occupy the 16-aligned region on disk.
            long eEnd = (long)e.DataOffset + (e.Encrypted ? (e.DataSize + 15) & ~15L : e.DataSize);
            if (eEnd > pkgSize)
                throw new InvalidOperationException(
                    $"Entry 0x{e.Id:X8} range 0x{e.DataOffset:X}..0x{eEnd:X} outside package (size 0x{pkgSize:X})");
            if (e.Encrypted && (e.DataOffset & 15) != 0)
                throw new InvalidOperationException(
                    $"Entry 0x{e.Id:X8} encrypted data offset 0x{e.DataOffset:X} is not 16-aligned");
        }
    }

    /// <summary>Builds the PKG entry list (shared with Assemble).</summary>
    private static List<BuildEntry> BuildAssembleEntries(Gp4Project project, IReadOnlyList<PfsSourceFile> files,
        string passcode, byte[][] dk, long innerPfsSize, List<(string Path, byte[] Data)>? sc0Files)
    {
        var entries = new List<BuildEntry>();

        entries.Add(new BuildEntry { Id = PkgEntryIds.Digests, Data = new byte[0] });
        entries.Add(new BuildEntry { Id = PkgEntryIds.EntryKeys, Data = BuildEntryKeys(project.ContentId, dk, passcode) });
        entries.Add(new BuildEntry { Id = PkgEntryIds.ImageKey, Data = new byte[256] });
        entries.Add(new BuildEntry { Id = PkgEntryIds.GeneralDigests, Data = new byte[0x180] });
        entries.Add(new BuildEntry { Id = PkgEntryIds.Metas, Data = new byte[0] });
        entries.Add(new BuildEntry { Id = PkgEntryIds.EntryNames, Data = new byte[0] });

        // Patch PKGs carry no license.dat/license.info (verified against the
        // original patch) — only base apps get the fixed placeholders.
        if (project.VolumeType != VolumeType.PkgPs4Patch)
        {
            entries.Add(new BuildEntry { Id = PkgEntryIds.LicenseDat, Data = new byte[0x400], KeyIndex = 3, Encrypted = true });
            entries.Add(new BuildEntry { Id = PkgEntryIds.LicenseInfo, Data = new byte[0x200], KeyIndex = 2, Encrypted = true });
        }
        entries.Add(new BuildEntry { Id = PkgEntryIds.PsReservedDat, Data = new byte[0x2000] });

        var sfo = new ParamSfo();
        sfo.SetInt("APP_TYPE", 1);
        sfo.SetString("APP_VER", project.AppVersion, 0x8);
        sfo.SetInt("ATTRIBUTE", 0x00800002);
        sfo.SetInt("ATTRIBUTE2", 0);
        sfo.SetString("CATEGORY", project.VolumeType == VolumeType.PkgPs4Patch ? "gp" : "gd", 0x4);
        sfo.SetString("CONTENT_ID", project.ContentId, 0x30);
        sfo.SetInt("DEV_FLAG", 0);
        sfo.SetInt("DOWNLOAD_DATA_SIZE", 0);
        sfo.SetString("FORMAT", "obs", 0x4);
        sfo.SetInt("PARENTAL_LEVEL", 5);
        sfo.SetInt("REMOTE_PLAY_KEY_ASSIGN", 0);
        for (int i = 1; i <= 7; i++) sfo.SetString($"SERVICE_ID_ADDCONT_ADD_{i}", "", 0x14);
        sfo.SetInt("SYSTEM_VER", 0x02700000);
        sfo.SetString("TITLE", project.Title, 0x80);
        sfo.SetString("TITLE_ID", project.TitleId, 0xC);
        for (int i = 1; i <= 4; i++) sfo.SetInt($"USER_DEFINED_PARAM_{i}", 0);
        sfo.SetString("VERSION", project.Version, 0x8);
        long img0Mb = innerPfsSize / (1000 * 1000);
        sfo.SetString("PUBTOOLINFO", $"c_date={DateTime.UtcNow:yyyyMMdd},img0_l0_size={img0Mb},img0_l1_size=0,img0_sc_ksize=512,img0_pc_ksize=832", 0x200);
        sfo.SetInt("PUBTOOLVER", 0x02890000);
        entries.Add(new BuildEntry { Id = PkgEntryIds.ParamSfo, Name = "param.sfo", Data = sfo.Serialize() });

        entries.Add(new BuildEntry { Id = PkgEntryIds.PlaygoChunkDat, Name = "playgo-chunk.dat", Data = MakePlayGoChunkDat(1) });
        entries.Add(new BuildEntry { Id = PkgEntryIds.PlaygoChunkSha, Name = "playgo-chunk.sha", Data = new byte[4] });
        entries.Add(new BuildEntry { Id = PkgEntryIds.PlaygoManifestXml, Name = "playgo-manifest.xml", Data = MakePlayGoManifest() });

        sc0Files ??= [];
        foreach (var (name, data) in sc0Files)
        {
            uint id = ResolveSc0EntryId(name);
            if (id == 0) continue;
            bool enc = id is PkgEntryIds.LicenseDat or PkgEntryIds.LicenseInfo
                or PkgEntryIds.NpBindDat or PkgEntryIds.NpTitleDat
                or PkgEntryIds.SelfInfoDat or PkgEntryIds.ImageInfoDat;
            // If the entry already exists (fixed placeholders like license.dat,
            // license.info, psreserved.dat), REPLACE its data with the real file
            // content — duplicate entry IDs make orbis reject the whole PKG.
            var existing = entries.FirstOrDefault(e => e.Id == id);
            if (existing != null)
            {
                existing.Name = name;
                existing.Data = data;
                continue;
            }
            entries.Add(new BuildEntry { Id = id, Name = name, Data = data,
                Encrypted = enc, KeyIndex = enc ? 3 : 0 });
        }
        return entries;
    }

    /// <summary>
    /// Builds a PKG using our pure C# assembler with a pre-built outer PFS blob.
    /// Used by buildtest for testing and comparison.
    /// </summary>
    public static void BuildCs(string gp4Path, string projectFolder, string outputPath,
        byte[] outerPfs, string passcode = DefaultPasscode)
    {
        var project = Gp4Project.Parse(File.ReadAllText(gp4Path));
        if (passcode.Length != 32)
            throw new ArgumentException("Passcode must be exactly 32 characters");
        if (project.ContentId.Length == 0)
            throw new ArgumentException("GP4 is missing content_id");

        var fileData = new List<(string Path, byte[] Data)>();
        foreach (var f in project.Files)
        {
            if (f.TargPath == "sce_sys/param.sfo") continue;
            string src = ResolveSource(projectFolder, f.OrigPath);
            if (!File.Exists(src)) continue;
            // Strip "Image0/" prefix — the inner PFS IS Image0, files inside don't need it
            string pfsPath = f.TargPath.StartsWith("Image0/", StringComparison.OrdinalIgnoreCase)
                ? f.TargPath["Image0/".Length..] : f.TargPath;
            fileData.Add((pfsPath, File.ReadAllBytes(src)));
        }

        if (project.VolumeType == VolumeType.PkgPs4App &&
            !fileData.Any(f => f.Path.Equals("sce_sys/keystone", StringComparison.OrdinalIgnoreCase)))
            fileData.Add(("sce_sys/keystone", PkgCrypto.CreateKeystone(passcode)));

        var dk = new byte[7][];
        for (uint i = 0; i < 7; i++)
            dk[i] = PkgCrypto.DeriveKey(project.ContentId, passcode, i);

        var pkg = Assemble(project, fileData, outerPfs, passcode, dk, 0);
        File.WriteAllBytes(outputPath, pkg);
    }

    /// <summary>
    /// Builds a PKG using orbis-pub-cmd's img_create as the assembly backend.
    /// </summary>
    public static void OrbisBuild(string gp4Path, string projectFolder, string outputPath,
        string passcode = DefaultPasscode, string? orbisPath = null)
    {
        orbisPath ??= FindOrbisPubCmd();
        if (orbisPath == null || !File.Exists(orbisPath))
            throw new FileNotFoundException("orbis-pub-cmd.exe not found.");

        if (!Directory.Exists(Path.Combine(Path.GetDirectoryName(orbisPath)!, "ext")))
            throw new DirectoryNotFoundException("orbis-pub-cmd needs an 'ext' folder nearby.");

        var project = Gp4Project.Parse(File.ReadAllText(gp4Path));
        var orbisContentId = MakeValidContentId(project.ContentId);
        var sfoDir = Path.Combine(projectFolder, "sce_sys");
        Directory.CreateDirectory(sfoDir);

        // Create param.sfo
        var sfo = new ParamSfo();
        sfo.SetInt("APP_TYPE", 1);
        sfo.SetString("APP_VER", project.AppVersion, 0x8);
        sfo.SetInt("ATTRIBUTE", 0x00800002);
        sfo.SetInt("ATTRIBUTE2", 0);
        sfo.SetString("CATEGORY", project.VolumeType == VolumeType.PkgPs4Patch ? "gp" : "gd", 0x4);
        sfo.SetString("CONTENT_ID", orbisContentId, 0x30);
        sfo.SetInt("DEV_FLAG", 0);
        sfo.SetInt("DOWNLOAD_DATA_SIZE", 0);
        sfo.SetString("FORMAT", "obs", 0x4);
        sfo.SetInt("PARENTAL_LEVEL", 5);
        sfo.SetInt("REMOTE_PLAY_KEY_ASSIGN", 0);
        for (int i = 1; i <= 7; i++) sfo.SetString($"SERVICE_ID_ADDCONT_ADD_{i}", "", 0x14);
        sfo.SetInt("SYSTEM_VER", 0x02700000);
        sfo.SetString("TITLE", project.Title, 0x80);
        sfo.SetString("TITLE_ID", "CUSA00001", 0xC);
        for (int i = 1; i <= 4; i++) sfo.SetInt($"USER_DEFINED_PARAM_{i}", 0);
        sfo.SetString("VERSION", project.Version, 0x8);
        sfo.SetString("PUBTOOLINFO", $"c_date={DateTime.UtcNow:yyyyMMdd},img0_l0_size=0,img0_l1_size=0,img0_sc_ksize=512,img0_pc_ksize=832", 0x200);
        sfo.SetInt("PUBTOOLVER", 0x02890000);
        File.WriteAllBytes(Path.Combine(sfoDir, "param.sfo"), sfo.Serialize());

        // Generate orbis-compatible GP4
        var orbisGp4 = Path.Combine(projectFolder, "_orbis_build.gp4");
        using (var w = new StreamWriter(orbisGp4, false, Encoding.UTF8))
        {
            w.WriteLine("<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>");
            w.WriteLine("<psproject fmt=\"gp4\" version=\"1000\">");
            w.WriteLine("  <volume>");
            w.WriteLine($"    <volume_type>{project.VolumeType.ToGp4String()}</volume_type>");
            w.WriteLine("    <volume_id></volume_id>");
            w.WriteLine($"    <volume_ts>{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}</volume_ts>");
            var escCid = System.Security.SecurityElement.Escape(orbisContentId);
            w.WriteLine($"    <package content_id=\"{escCid}\" passcode=\"{passcode}\" storage_type=\"digital50\" app_type=\"full\" />");
            w.WriteLine("    <chunk_info chunk_count=\"1\" scenario_count=\"1\">");
            w.WriteLine("      <chunks><chunk id=\"0\" layer_no=\"0\" label=\"Chunk #0\" /></chunks>");
            w.WriteLine("      <scenarios default_id=\"0\"><scenario id=\"0\" type=\"sp\" initial_chunk_count=\"1\" label=\"Scenario #0\">0</scenario></scenarios>");
            w.WriteLine("    </chunk_info>");
            w.WriteLine("  </volume>");
            w.WriteLine("  <files img_no=\"0\">");
            w.WriteLine("    <file targ_path=\"sce_sys/param.sfo\" orig_path=\"sce_sys/param.sfo\" />");
            foreach (var f in project.Files)
            {
                if (f.TargPath == "sce_sys/param.sfo") continue;
                var safePath = SanitizeForOrbis(f.TargPath, projectFolder);
                var esc = System.Security.SecurityElement.Escape(safePath);
                w.WriteLine($"    <file targ_path=\"{esc}\" orig_path=\"{esc}\" />");
            }
            w.WriteLine("  </files>");
            w.WriteLine("  <rootdir />");
            w.WriteLine("</psproject>");
        }

        // Invoke orbis-pub-cmd
        var psi = new ProcessStartInfo
        {
            FileName = orbisPath,
            Arguments = $"img_create \"{orbisGp4}\" \"{outputPath}\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi)!;
        proc.WaitForExit();
        if (proc.ExitCode != 0)
            throw new Exception($"orbis-pub-cmd img_create failed (exit {proc.ExitCode}): {proc.StandardError.ReadToEnd()}");
    }

    // ─── C# PKG assembler ───────────────────────────────────────────

    private static long ImageStart(uint end) =>
        Math.Max((end + PfsFormat.PfsImageAlignment - 1) & ~(PfsFormat.PfsImageAlignment - 1),
                 PfsFormat.PfsImageAlignment);

    private static uint PlaceEntries(List<BuildEntry> entries)
    {
        int count = entries.Count;
        uint nextOffset = TableOffset + (uint)(count * 32);
        foreach (var e in entries)
        {
            switch (e.Id)
            {
                case PkgEntryIds.EntryKeys: e.DataOffset = 0x2000; e.DataSize = 2048; continue;
                case PkgEntryIds.ImageKey: e.DataOffset = 0x2800; e.DataSize = 256; continue;
                case PkgEntryIds.GeneralDigests: e.DataOffset = 0x2900; e.DataSize = 0x180; continue;
                case PkgEntryIds.Metas: e.DataOffset = TableOffset; e.DataSize = (uint)(count * 32); continue;
                default:
                    e.DataOffset = nextOffset;
                    // Table DataSize = LOGICAL size (verified: the original
                    // Digimon stores npbind.dat as 532, not 544). Encrypted
                    // entries occupy the 16-aligned region on disk — the
                    // offset-advance below aligns it.
                    e.DataSize = (uint)e.Data.Length;
                    break;
            }
            nextOffset = checked(nextOffset + e.DataSize + 15U) & ~15U;
        }
        return nextOffset;
    }

    private sealed class BuildEntry
    {
        public uint Id;
        public string? Name;
        public int KeyIndex;
        public bool Encrypted;
        public byte[] Data = [];
        public uint DataOffset;
        public uint DataSize;
    }

    private static byte[] Assemble(Gp4Project project, List<(string Path, byte[] Data)> files,
        byte[] outerPfs, string passcode, byte[][] dk, long innerPfsSize,
        List<(string Path, byte[] Data)>? sc0Files = null, long outerDataStart = 0,
        BuildOptions? options = null)
    {
        options ??= new BuildOptions();
        var entries = new List<BuildEntry>();

        // Meta entries
        entries.Add(new BuildEntry { Id = PkgEntryIds.Digests, Data = new byte[0] });
        entries.Add(new BuildEntry { Id = PkgEntryIds.EntryKeys, Data = BuildEntryKeys(project.ContentId, dk, passcode) });
        entries.Add(new BuildEntry { Id = PkgEntryIds.ImageKey, Data = new byte[256] });
        entries.Add(new BuildEntry { Id = PkgEntryIds.GeneralDigests, Data = new byte[0x180] });
        entries.Add(new BuildEntry { Id = PkgEntryIds.Metas, Data = new byte[0] });
        entries.Add(new BuildEntry { Id = PkgEntryIds.EntryNames, Data = new byte[0] });

        // System entries
        // Patch PKGs carry no license.dat/license.info (verified against the
        // original patch) — only base apps get the fixed placeholders.
        if (project.VolumeType != VolumeType.PkgPs4Patch)
        {
            entries.Add(new BuildEntry { Id = PkgEntryIds.LicenseDat, Data = new byte[0x400], KeyIndex = 3, Encrypted = true });
            entries.Add(new BuildEntry { Id = PkgEntryIds.LicenseInfo, Data = new byte[0x200], KeyIndex = 2, Encrypted = true });
        }
        entries.Add(new BuildEntry { Id = PkgEntryIds.PsReservedDat, Data = new byte[0x2000] });

        // param.sfo
        var sfo = new ParamSfo();
        sfo.SetInt("APP_TYPE", 1);
        sfo.SetString("APP_VER", project.AppVersion, 0x8);
        sfo.SetInt("ATTRIBUTE", 0x00800002);
        sfo.SetInt("ATTRIBUTE2", 0);
        sfo.SetString("CATEGORY", project.VolumeType == VolumeType.PkgPs4Patch ? "gp" : "gd", 0x4);
        sfo.SetString("CONTENT_ID", project.ContentId, 0x30);
        sfo.SetInt("DEV_FLAG", 0);
        sfo.SetInt("DOWNLOAD_DATA_SIZE", 0);
        sfo.SetString("FORMAT", "obs", 0x4);
        sfo.SetInt("PARENTAL_LEVEL", 5);
        sfo.SetInt("REMOTE_PLAY_KEY_ASSIGN", 0);
        for (int i = 1; i <= 7; i++) sfo.SetString($"SERVICE_ID_ADDCONT_ADD_{i}", "", 0x14);
        sfo.SetInt("SYSTEM_VER", 0x02700000);
        sfo.SetString("TITLE", project.Title, 0x80);
        sfo.SetString("TITLE_ID", project.TitleId, 0xC);
        for (int i = 1; i <= 4; i++) sfo.SetInt($"USER_DEFINED_PARAM_{i}", 0);
        sfo.SetString("VERSION", project.Version, 0x8);
        long img0Mb = innerPfsSize / (1000 * 1000);
        sfo.SetString("PUBTOOLINFO", $"c_date={DateTime.UtcNow:yyyyMMdd},img0_l0_size={img0Mb},img0_l1_size=0,img0_sc_ksize=512,img0_pc_ksize=832", 0x200);
        sfo.SetInt("PUBTOOLVER", 0x02890000);
        entries.Add(new BuildEntry { Id = PkgEntryIds.ParamSfo, Name = "param.sfo", Data = sfo.Serialize() });

        // PlayGo entries
        entries.Add(new BuildEntry { Id = PkgEntryIds.PlaygoChunkDat, Name = "playgo-chunk.dat", Data = MakePlayGoChunkDat(1) });
        entries.Add(new BuildEntry { Id = PkgEntryIds.PlaygoChunkSha, Name = "playgo-chunk.sha", Data = new byte[4] });
        entries.Add(new BuildEntry { Id = PkgEntryIds.PlaygoManifestXml, Name = "playgo-manifest.xml", Data = MakePlayGoManifest() });

        // User files go into the inner PFS only, NOT as PKG entries.
        // (LibOrbisPkg does the same — only known Sc0 system files get PKG entries.)

        // GP4-provided Sc0 files become PKG entries with known IDs
        sc0Files ??= [];
        foreach (var (name, data) in sc0Files)
        {
            uint id = PkgEntryNames.Known.FirstOrDefault(kv => kv.Value == name).Key;
            if (id == 0) continue; // skip unknown files
            bool enc = id is PkgEntryIds.LicenseDat or PkgEntryIds.LicenseInfo
                or PkgEntryIds.NpBindDat or PkgEntryIds.NpTitleDat
                or PkgEntryIds.SelfInfoDat or PkgEntryIds.ImageInfoDat;
            // Replace fixed placeholders (license.dat, license.info, psreserved.dat)
            // with the real file content — duplicate IDs make orbis reject the PKG.
            var existing = entries.FirstOrDefault(e => e.Id == id);
            if (existing != null)
            {
                existing.Name = name;
                existing.Data = data;
                continue;
            }
            entries.Add(new BuildEntry { Id = id, Name = name, Data = data,
                Encrypted = enc, KeyIndex = enc ? 3 : 0 });
        }

        // Sort by ID
        entries = entries.OrderBy(e => e.Id).ToList();
        int count = entries.Count;

        // Build name table
        var namesEntry = entries.First(e => e.Id == PkgEntryIds.EntryNames);
        var named = entries.Where(e => e.Name != null).ToList();
        var nameOffsets = new Dictionary<string, int> { [""] = 0 };
        using (var nb = new MemoryStream())
        {
            nb.WriteByte(0);
            int off = 1;
            foreach (var e in named)
            {
                nameOffsets[e.Name!] = off;
                nb.Write(Encoding.ASCII.GetBytes(e.Name!));
                nb.WriteByte(0);
                off += e.Name!.Length + 1;
            }
            namesEntry.Data = nb.ToArray();
        }
        namesEntry.DataSize = (uint)namesEntry.Data.Length;

        // Digests placeholder
        var digestsEntry = entries.First(e => e.Id == PkgEntryIds.Digests);
        digestsEntry.Data = new byte[count * 32];
        digestsEntry.DataSize = (uint)digestsEntry.Data.Length;

        // Assign offsets
        uint nextOffset = PlaceEntries(entries);

        // Build entry table
        var table = new byte[count * 32];
        for (int i = 0; i < count; i++)
        {
            var e = entries[i];
            uint flags1 = e.Id switch
            {
                PkgEntryIds.Digests => 0x40000000,
                PkgEntryIds.EntryKeys => 0x60000000,
                PkgEntryIds.ImageKey => 0xE0000000,
                PkgEntryIds.GeneralDigests => 0x60000000,
                PkgEntryIds.Metas => 0x60000000,
                PkgEntryIds.EntryNames => 0x40000000,
                _ => e.Encrypted ? 0x80000000u : 0u,
            };
            uint flags2 = e.Id switch
            {
                PkgEntryIds.ImageKey => 3u << 12,
                _ => e.Encrypted ? (uint)(e.KeyIndex << 12) : 0u,
            };
            WriteBe32(table, i * 32 + 0, e.Id);
            WriteBe32(table, i * 32 + 4, e.Name != null && nameOffsets.TryGetValue(e.Name, out var no) ? (uint)no : 0);
            WriteBe32(table, i * 32 + 8, flags1);
            WriteBe32(table, i * 32 + 12, flags2);
            WriteBe32(table, i * 32 + 16, e.DataOffset);
            WriteBe32(table, i * 32 + 20, e.Id == PkgEntryIds.Metas ? (uint)table.Length : e.DataSize);
        }

        // Metas = table itself
        var metasEntry = entries.First(e => e.Id == PkgEntryIds.Metas);
        metasEntry.Data = table;
        metasEntry.DataSize = (uint)table.Length;

        // Encrypt entries
        foreach (var e in entries)
        {
            if (e.Id == PkgEntryIds.ImageKey) continue;
            if (e.Encrypted)
            {
                var ivKey = EntryIvKey(table, entries.IndexOf(e), dk[e.KeyIndex]);
                // EncryptAesCbc returns the FULL padded ciphertext (16-aligned);
                // the table DataSize stays the LOGICAL size (see offset pass).
                e.Data = PkgCrypto.EncryptAesCbc(ivKey.Key, ivKey.Iv, e.Data, e.Data.Length);
            }
        }
        var imageKeyEntry = entries.First(e => e.Id == PkgEntryIds.ImageKey);
        byte[] rsaImageKey = PkgCrypto.RSA2048EncryptKey(PkgKeySet.Standard.FakeKeyset.Modulus, dk[1]);
        var imageIvKey = EntryIvKey(table, entries.IndexOf(imageKeyEntry), dk[3]);
        imageKeyEntry.Data = PkgCrypto.EncryptAesCbc(imageIvKey.Key, imageIvKey.Iv, rsaImageKey, 256);

        // Compute entry digests
        var digestBuf = digestsEntry.Data;
        for (int i = 1; i < count; i++)
        {
            var e = entries[i];
            long stored = e.Encrypted ? (e.DataSize + 15) & ~15L : e.DataSize;
            var padded = new byte[stored];
            Buffer.BlockCopy(e.Data, 0, padded, 0, Math.Min(e.Data.Length, padded.Length));
            byte[] hash = PkgCrypto.Sha256(padded);
            Buffer.BlockCopy(hash, 0, digestBuf, i * 32, 32);
        }

        // Assemble body
        // orbis requires pfs_image_offset aligned to 0x80000 (LibOrbisPkg:
        // body_size = Align(body_offset + bodySize, 0x80000) - body_offset).
        // A misaligned offset makes orbis reject the whole PKG.
        long pfsOffset = ImageStart(nextOffset);
        long rawSize = pfsOffset + outerPfs.Length;
        const long MinPkgSize = 0x100000;
        const long PkgAlign = 0x8000;
        if (rawSize < MinPkgSize) rawSize = MinPkgSize;
        if (rawSize % PkgAlign != 0) rawSize += PkgAlign - (rawSize % PkgAlign);

        // Fail fast on structural invariants before writing anything.
        ValidateAssemblyInvariants(entries, pfsOffset, outerPfs.Length, rawSize);
        var pkg = new byte[rawSize];

        foreach (var e in entries)
            if (e.Data.Length > 0)
                Buffer.BlockCopy(e.Data, 0, pkg, (int)e.DataOffset, e.Data.Length);
        Buffer.BlockCopy(outerPfs, 0, pkg, (int)pfsOffset, outerPfs.Length);

        // Header
        WriteBe32(pkg, 0x00, 0x7F434E54);
        WriteBe32(pkg, 0x04, 0x00000001);
        WriteBe32(pkg, 0x0C, 0x0000000F);
        WriteBe32(pkg, 0x10, (uint)count);
        WriteBe16(pkg, 0x14, 6);
        WriteBe16(pkg, 0x16, (ushort)count);
        WriteBe32(pkg, 0x18, TableOffset);
        // main_ent_data_size = EntryKeys(0x800) + ImageKey(0x100) + GeneralDigests(0x180) + Metas(count*32) + Digests(count*32)
        WriteBe32(pkg, 0x1C, 0x800 + 0x100 + 0x180 + 2u * (uint)(count * 32));
        WriteBe64(pkg, 0x20, BodyOffset);
        WriteBe64(pkg, 0x28, (ulong)(pfsOffset - BodyOffset));
        var cid = Encoding.ASCII.GetBytes(project.ContentId);
        Buffer.BlockCopy(cid, 0, pkg, 0x40, Math.Min(cid.Length, 48));
        WriteBe32(pkg, 0x70, 0x0000000F);
        WriteBe32(pkg, 0x74, options.ContentTypeOverride ?? (uint)(project.VolumeType == VolumeType.PkgPs4Patch ? 0x1E : project.VolumeType == VolumeType.PkgPs4App ? 0x1A : 0x1B));
        WriteBe32(pkg, 0x78, options.ContentFlagsOverride ?? (project.VolumeType == VolumeType.PkgPs4Patch ? 0x48000000u : 0x0A000000u));
        // promote_size = pfs_image_offset (matches original FPKGs)
        WriteBe32(pkg, 0x7C, (uint)pfsOffset);
        WriteBe32(pkg, 0x80, 0x20161020);
        WriteBe32(pkg, 0x84, 0x01738551);
        WriteBe32(pkg, 0x98, 0);
        WriteBe32(pkg, 0x9C, 1);
        WriteBe32(pkg, 0x400, 1);
        WriteBe32(pkg, 0x404, 1);
        WriteBe64(pkg, 0x408, 0x8000000000000000UL | 0x3CC);
        WriteBe64(pkg, 0x410, (ulong)pfsOffset);
        WriteBe64(pkg, 0x418, (ulong)outerPfs.Length);
        WriteBe64(pkg, 0x420, 0);
        WriteBe64(pkg, 0x428, (ulong)pkg.Length);
        WriteBe64(pkg, 0x430, (ulong)pkg.Length);
        WriteBe32(pkg, 0x438, 0x10000);
        WriteBe32(pkg, 0x43C, (uint)Math.Max(0x140000, (outerDataStart * 0x10000 + 0x500000) / 2));

        // Digests
        using (var ms = new MemoryStream())
        {
            foreach (var eid in new[] { PkgEntryIds.EntryKeys, PkgEntryIds.ImageKey, PkgEntryIds.GeneralDigests, PkgEntryIds.Metas, PkgEntryIds.Digests })
            {
                var e = entries.First(x => x.Id == eid);
                ms.Write(e.Data, 0, e.Data.Length);
            }
            Buffer.BlockCopy(PkgCrypto.Sha256(ms.ToArray()), 0, pkg, 0x100, 32);
        }
        using (var ms = new MemoryStream())
        {
            const int scCount = 6;
            foreach (var eid in new[] { PkgEntryIds.EntryKeys, PkgEntryIds.ImageKey, PkgEntryIds.GeneralDigests, PkgEntryIds.Metas })
            {
                var e = entries.First(x => x.Id == eid);
                int len = eid == PkgEntryIds.Metas ? scCount * 32 : e.Data.Length;
                ms.Write(e.Data, 0, len);
            }
            Buffer.BlockCopy(PkgCrypto.Sha256(ms.ToArray()), 0, pkg, 0x120, 32);
        }
        Buffer.BlockCopy(PkgCrypto.Sha256(digestsEntry.Data), 0, pkg, 0x140, 32);
        Buffer.BlockCopy(PkgCrypto.Sha256(pkg.AsSpan((int)BodyOffset, (int)(pfsOffset - BodyOffset)).ToArray()), 0, pkg, 0x160, 32);
        Buffer.BlockCopy(PkgCrypto.Sha256(outerPfs), 0, pkg, 0x440, 32);
        Buffer.BlockCopy(PkgCrypto.Sha256(outerPfs.AsSpan(0, Math.Min(0x10000, outerPfs.Length)).ToArray()), 0, pkg, 0x460, 32);

        // Entry table
        Buffer.BlockCopy(table, 0, pkg, (int)TableOffset, table.Length);

        // Header digest + signature
        var headerDigest = PkgCrypto.Sha256(pkg.AsSpan(0, 0xFE0).ToArray());
        Buffer.BlockCopy(headerDigest, 0, pkg, 0xFE0, 32);
        var headerSha = PkgCrypto.Sha256(pkg.AsSpan(0, 0x1000).ToArray());
        var signature = PkgCrypto.RSA2048EncryptKey(PkgKeySet.PkgPublicKeys[3], headerSha);
        Buffer.BlockCopy(signature, 0, pkg, 0x1000, 256);
        return pkg;
    }

    private static byte[] BuildEntryKeys(string contentId, byte[][] dk, string passcode)
    {
        var seedDigest = PkgCrypto.Sha256(Encoding.ASCII.GetBytes(contentId.PadRight(48, '\0')));
        var data = new byte[32 + 7 * 32 + 7 * 256];
        Buffer.BlockCopy(seedDigest, 0, data, 0, 32);
        for (int i = 0; i < 7; i++)
        {
            var digest = (byte[])PkgCrypto.Sha256(dk[i]).Clone();
            for (int j = 0; j < 32; j++) digest[j] ^= dk[i][j];
            Buffer.BlockCopy(digest, 0, data, 32 + i * 32, 32);
            byte[] value = i == 0 ? Encoding.ASCII.GetBytes(passcode) : dk[i];
            byte[] enc = PkgCrypto.RSA2048EncryptKey(PkgKeySet.PkgPublicKeys[i], value);
            Buffer.BlockCopy(enc, 0, data, 32 + 7 * 32 + i * 256, 256);
        }
        return data;
    }

    private static (byte[] Iv, byte[] Key) EntryIvKey(byte[] table, int index, byte[] dk)
    {
        var material = new byte[64];
        Buffer.BlockCopy(table, index * 32, material, 0, 32);
        Buffer.BlockCopy(dk, 0, material, 32, 32);
        var hash = PkgCrypto.Sha256(material);
        return (hash[..16], hash[16..]);
    }

    private static byte[] MakePlayGoChunkDat(int chunkCount)
    {
        var data = new byte[4 + chunkCount * 12];
        WriteBe32(data, 0, (uint)chunkCount);
        for (int i = 0; i < chunkCount; i++)
        {
            WriteBe32(data, 4 + i * 12, 0);
            WriteBe32(data, 8 + i * 12, 1);
            WriteBe32(data, 12 + i * 12, 0);
        }
        return data;
    }

    private static byte[] MakePlayGoManifest() => Encoding.ASCII.GetBytes(
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
        "<playgo_manifest>\n" +
        "  <scenarios default_id=\"0\">\n" +
        "    <scenario id=\"0\" type=\"sp\" initial_chunk_count=\"1\" label=\"Scenario #0\">0</scenario>\n" +
        "  </scenarios>\n" +
        "</playgo_manifest>\n");

    // ─── Helpers ─────────────────────────────────────────────────────

    private static void WriteBe32(byte[] b, int o, uint v)
    {
        b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16);
        b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
    }
    private static void WriteBe16(byte[] b, int o, ushort v)
    {
        b[o] = (byte)(v >> 8); b[o + 1] = (byte)v;
    }
    private static void WriteBe64(byte[] b, int o, ulong v)
    {
        for (int i = 0; i < 8; i++) b[o + i] = (byte)(v >> (56 - 8 * i));
    }

    /// <summary>Copies file to ASCII-safe path if original has non-ASCII chars orbis can't handle.</summary>
    private static string SanitizeForOrbis(string entryPath, string projectFolder)
    {
        var src = Path.Combine(projectFolder, entryPath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(src)) return entryPath;
        bool needs = false;
        foreach (var c in entryPath) if (c > 127) { needs = true; break; }
        if (!needs) return entryPath;
        var safe = System.Text.RegularExpressions.Regex.Replace(entryPath, @"[^\x00-\x7F]",
            m => "_x" + ((int)m.Value[0]).ToString("X2") + "_");
        var dst = Path.Combine(projectFolder, safe.Replace('/', Path.DirectorySeparatorChar));
        var dstDir = Path.GetDirectoryName(dst);
        if (dstDir != null) Directory.CreateDirectory(dstDir);
        if (!File.Exists(dst)) File.Copy(src, dst);
        return safe;
    }

    private static string MakeValidContentId(string cid)
    {
        if (cid.Length == 36 && cid[6] == '-' && cid[16] == '_' && cid[19] == '-') return cid;
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.ASCII.GetBytes(cid))).ToLowerInvariant();
        return $"EP0001-CUSA00001_00-{hash[..16].ToUpperInvariant()}";
    }

    private static string? FindOrbisPubCmd()
    {
        var candidates = new[] {
            Path.Combine(AppContext.BaseDirectory, "orbis-pub-cmd.exe"),
            Path.Combine(Environment.CurrentDirectory, "orbis-pub-cmd.exe"),
        };
        var dir = Environment.CurrentDirectory;
        for (int i = 0; i < 5; i++)
        {
            var p = Path.Combine(dir, "orbis-pub-cmd.exe");
            if (File.Exists(p)) return p;
            dir = Path.GetDirectoryName(dir);
            if (dir == null) break;
        }
        return candidates.FirstOrDefault(File.Exists);
    }
}

internal static class VolumeTypeExtensions
{
    public static string ToGp4String(this VolumeType t) => t switch
    {
        VolumeType.PkgPs4App => "pkg_ps4_app",
        VolumeType.PkgPs4Patch => "pkg_ps4_patch",
        VolumeType.PkgPs4AcData => "pkg_ps4_ac_data",
        _ => "pkg_ps4_app"
    };
}
