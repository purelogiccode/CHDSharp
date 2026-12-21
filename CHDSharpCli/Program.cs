using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CHDSharp.Encoder;
using CHDSharp.Utils;
using Serilog;
using Serilog.Extensions.Logging;

// ReSharper disable once CheckNamespace
namespace CHDSharp.Cli;

/// <summary>
///     Command-line entry point for CHDSharp. Provides file verification, random-access testing,
///     CD TOC inspection, CUE sheet generation, CHD classification, parent/child CHD validation,
///     and CHD creation (raw and CUE/BIN CD images).
///     Uses Serilog for console logging throughout.
/// </summary>
internal static partial class Program
{
    private static int _exitPrompted;

    // chdman.cpp:2749 variable regex — (%*)(%([+-]?\d+)?([a-zA-Z]))
    // Named groups: lead = leading literal %s (escape check), spec = full %spec,
    // part = printf width/sign, type = conversion letter (e.g. 't' for track number).
    private static readonly Regex ChdmanVariablesRegex = MyRegex();

    /// <summary>
    ///     Application entry point. Parses command-line arguments and dispatches to the
    ///     appropriate operation: directory scanning, random-access test, list-based verification,
    ///     parent/child test, TOC dump, CUE sheet generation, CHD classification, or CHD creation.
    /// </summary>
    /// <param name="args">Command-line arguments defining the operation and its parameters.</param>
    private static int Main(string[] args)
    {
        var logPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CHDSharp",
            "logs",
            "chdsharp-.log"
        );

        var serilogLogger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Console(
                outputTemplate: "{Message:lj}{NewLine}{Exception}"
                ,
                formatProvider: CultureInfo.InvariantCulture)
            .WriteTo.File(
                logPath,
                outputTemplate:
                "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}",
                formatProvider: CultureInfo.InvariantCulture,
                rollingInterval: RollingInterval.Day)
            .WriteTo.Sink(new BugReportSink(new EnvironmentSnapshot("CHDSharpCli")))
            .CreateLogger();

        Log.Logger = serilogLogger;
        Chd.LoggerFactory = new SerilogLoggerFactory(serilogLogger);

        // CHDSHARP_NO_TELEMETRY=1 (used by CI/tests) skips the launch-stats hit and version check.
        var telemetryDisabled = string.Equals(
            Environment.GetEnvironmentVariable("CHDSHARP_NO_TELEMETRY"),
            "1",
            StringComparison.Ordinal
        );
        if (!telemetryDisabled)
        {
            ApplicationStatsService.TrackLaunch("chdsharp");
            VersionCheckService.CheckAndNotify();
        }

        try
        {
            var sw = new Stopwatch();
            sw.Start();

            // Normalize command: support both chdman-style ("info") and legacy-style ("--info")
            var rawCommand = args.Length > 0 ? args[0] : null;
            var command = NormalizeCommand(rawCommand);
            var cmdArgs = args.Length > 1 ? args[1..] : Array.Empty<string>();

            if (command is "help" or null)
            {
                if (cmdArgs.Length > 0)
                    PrintCommandHelp(cmdArgs[0]);
                else
                    PrintUsage();

                WaitForExitIfDoubleClicked();
                return 0;
            }

            switch (command)
            {
                case "random" when cmdArgs.Length < 1:
                    serilogLogger.UserError("random requires a .chd file path");
                    return 1;
                case "random":
                    RandomAccessTest(ParseInput(cmdArgs, 0));
                    serilogLogger.Information("Done:  Time = {Time}", sw.Elapsed.TotalSeconds);
                    return 0;
                case "list" when cmdArgs.Length < 1:
                    serilogLogger.UserError("list requires a text file of .chd paths");
                    return 1;
                case "list":
                    VerifyList(ParseInput(cmdArgs, 0));
                    serilogLogger.Information("Done:  Time = {Time}", sw.Elapsed.TotalSeconds);
                    return 0;
                case "parent" when cmdArgs.Length < 2:
                    serilogLogger.UserError("parent requires <child.chd> <parent.chd>");
                    return 1;
                case "parent":
                    ParentTest(ParseInput(cmdArgs, 0), ParseInput(cmdArgs, 1));
                    serilogLogger.Information("Done:  Time = {Time}", sw.Elapsed.TotalSeconds);
                    return 0;
                case "toc" when cmdArgs.Length < 1:
                    serilogLogger.UserError("toc requires a .chd file path");
                    return 1;
                case "toc":
                    TocTest(ParseInput(cmdArgs, 0));
                    serilogLogger.Information("Done:  Time = {Time}", sw.Elapsed.TotalSeconds);
                    return 0;
                case "cue" when cmdArgs.Length < 1:
                    serilogLogger.UserError("cue requires a .chd file path");
                    return 1;
                case "cue":
                    CueTest(
                        ParseInput(cmdArgs, 0),
                        cmdArgs.Length >= 2 ? ParseInput(cmdArgs, 1) : null
                    );
                    serilogLogger.Information("Done:  Time = {Time}", sw.Elapsed.TotalSeconds);
                    return 0;
                case "classify" when cmdArgs.Length < 1:
                    serilogLogger.UserError("classify requires a .chd file path");
                    return 1;
                case "classify":
                    ClassifyTest(ParseInput(cmdArgs, 0));
                    serilogLogger.Information("Done:  Time = {Time}", sw.Elapsed.TotalSeconds);
                    return 0;
                case "createraw" or "create":
                {
                    var (inp, outp, rest) = ParseCreateArgs(cmdArgs);
                    if (inp == null || outp == null)
                    {
                        Console.Error.WriteLine("Error: Required parameters missing");
                        serilogLogger.UserError(
                            "createraw requires --input <file> --output <file> (or positional args)"
                        );
                        PrintCommandHelp("createraw");
                        return 1;
                    }

                    var created = CreateRawTest(inp, outp, rest);
                    serilogLogger.Information("Done:  Time = {Time}", sw.Elapsed.TotalSeconds);
                    return created ? 0 : 1;
                }
                case "createcd":
                {
                    var (inp, outp, rest) = ParseCreateArgs(cmdArgs);
                    if (inp == null || outp == null)
                    {
                        Console.Error.WriteLine("Error: Required parameters missing");
                        serilogLogger.UserError(
                            "createcd requires --input <file> --output <file> (or positional args)"
                        );
                        PrintCommandHelp("createcd");
                        return 1;
                    }

                    var okCd = CreateCdTest(inp, outp, rest);
                    serilogLogger.Information("Done:  Time = {Time}", sw.Elapsed.TotalSeconds);
                    return okCd ? 0 : 1;
                }
                case "createhd":
                {
                    var (inp, outp, rest) = ParseCreateArgs(cmdArgs);
                    if (outp == null)
                    {
                        Console.Error.WriteLine("Error: Required parameters missing");
                        serilogLogger.UserError("createhd requires --output <file>");
                        PrintCommandHelp("createhd");
                        return 1;
                    }

                    var okHd = CreateHdTest(inp, outp, rest);
                    serilogLogger.Information("Done:  Time = {Time}", sw.Elapsed.TotalSeconds);
                    return okHd ? 0 : 1;
                }
                case "createdvd":
                {
                    var (inp, outp, rest) = ParseCreateArgs(cmdArgs);
                    if (inp == null || outp == null)
                    {
                        Console.Error.WriteLine("Error: Required parameters missing");
                        serilogLogger.UserError(
                            "createdvd requires --input <file> --output <file> (or positional args)"
                        );
                        PrintCommandHelp("createdvd");
                        return 1;
                    }

                    var okDvd = CreateDvdTest(inp, outp, rest);
                    serilogLogger.Information("Done:  Time = {Time}", sw.Elapsed.TotalSeconds);
                    return okDvd ? 0 : 1;
                }
                case "createld":
                {
                    var (inp, outp, rest) = ParseCreateArgs(cmdArgs);
                    if (inp == null || outp == null)
                    {
                        Console.Error.WriteLine("Error: Required parameters missing");
                        serilogLogger.UserError(
                            "createld requires --input <file> --output <file> (or positional args)"
                        );
                        PrintCommandHelp("createld");
                        return 1;
                    }

                    var okLd = CreateLdTest(inp, outp, rest);
                    serilogLogger.Information("Done:  Time = {Time}", sw.Elapsed.TotalSeconds);
                    return okLd ? 0 : 1;
                }
                case "extractraw" or "extracthd" or "extractdvd":
                {
                    var (inp, outp, rest) = ParseCreateArgs(cmdArgs);
                    if (inp == null || outp == null)
                    {
                        Console.Error.WriteLine("Error: Required parameters missing");
                        serilogLogger.UserError(
                            "{Command} requires --input <file> --output <file>",
                            command
                        );
                        PrintCommandHelp(command);
                        return 1;
                    }

                    var okExtractRaw = ExtractRawTest(inp, outp, rest);
                    serilogLogger.Information("Done:  Time = {Time}", sw.Elapsed.TotalSeconds);
                    return okExtractRaw ? 0 : 1;
                }
                case "extractcd":
                {
                    var (inp, outp, rest) = ParseCreateArgs(cmdArgs);
                    if (inp == null || outp == null)
                    {
                        Console.Error.WriteLine("Error: Required parameters missing");
                        serilogLogger.UserError("extractcd requires --input <file> --output <file>");
                        PrintCommandHelp("extractcd");
                        return 1;
                    }

                    var okExtractCd = ExtractCdTest(inp, outp, rest);
                    serilogLogger.Information("Done:  Time = {Time}", sw.Elapsed.TotalSeconds);
                    return okExtractCd ? 0 : 1;
                }
                case "extractld":
                {
                    var (inp, outp, rest) = ParseCreateArgs(cmdArgs);
                    if (inp == null || outp == null)
                    {
                        Console.Error.WriteLine("Error: Required parameters missing");
                        serilogLogger.UserError("extractld requires --input <file> --output <file>");
                        PrintCommandHelp("extractld");
                        return 1;
                    }

                    var okExtractLd = ExtractLdTest(inp, outp, rest);
                    serilogLogger.Information("Done:  Time = {Time}", sw.Elapsed.TotalSeconds);
                    return okExtractLd ? 0 : 1;
                }
                case "listtemplates":
                    ListTemplates();
                    return 0;
                case "copy":
                {
                    var (inp, outp, rest) = ParseCreateArgs(cmdArgs);
                    if (inp == null || outp == null)
                    {
                        Console.Error.WriteLine("Error: Required parameters missing");
                        serilogLogger.UserError(
                            "copy requires --input <file> --output <file> (or positional args)"
                        );
                        PrintCommandHelp("copy");
                        return 1;
                    }

                    var okCopy = CopyTest(inp, outp, rest);
                    serilogLogger.Information("Done:  Time = {Time}", sw.Elapsed.TotalSeconds);
                    return okCopy ? 0 : 1;
                }
                case "verify" when cmdArgs.Length < 1:
                    Console.Error.WriteLine("Error: Required parameters missing");
                    serilogLogger.UserError("verify requires a .chd file path");
                    PrintCommandHelp("verify");
                    return 1;
                case "verify":
                    // Pass the full arg list so the strict option validation (duplicate
                    // -i/--input detection etc.) matches chdman's core_options parser.
                    var verified = VerifyTest(cmdArgs);
                    serilogLogger.Information("Done:  Time = {Time}", sw.Elapsed.TotalSeconds);
                    return verified ? 0 : 1;
                case "info" when cmdArgs.Length < 1:
                    Console.Error.WriteLine("Error: Required parameters missing");
                    serilogLogger.UserError("info requires a .chd file path");
                    PrintCommandHelp("info");
                    return 1;
                case "info":
                    var infoOk = InfoTest(cmdArgs);
                    serilogLogger.Information("Done:  Time = {Time}", sw.Elapsed.TotalSeconds);
                    return infoOk ? 0 : 1;
                case "detect" when cmdArgs.Length < 1:
                    serilogLogger.UserError("detect requires a file path");
                    return 1;
                case "detect":
                    DetectTest(ParseInput(cmdArgs, 0));
                    serilogLogger.Information("Done:  Time = {Time}", sw.Elapsed.TotalSeconds);
                    return 0;
                case "dumpmeta":
                    DumpMetaTest(cmdArgs);
                    // No trailing console line: without -o, dumpmeta writes raw metadata bytes to stdout.
                    return 0;
                case "hash":
                    return HashTest(cmdArgs) ? 0 : 1;
                case "batch":
                {
                    var (inp, outp, rest) = ParseCreateArgs(cmdArgs);
                    if (inp == null || outp == null)
                    {
                        serilogLogger.UserError("batch requires --input <dir> --output <dir>");
                        return 1;
                    }

                    BatchTest(inp, outp, rest);
                    serilogLogger.Information("Done:  Time = {Time}", sw.Elapsed.TotalSeconds);
                    return 0;
                }
                case "addmeta":
                    AddMetaTest(cmdArgs);
                    serilogLogger.Information("Done:  Time = {Time}", sw.Elapsed.TotalSeconds);
                    return 0;
                case "delmeta":
                    DeleteMetaTest(cmdArgs);
                    serilogLogger.Information("Done:  Time = {Time}", sw.Elapsed.TotalSeconds);
                    return 0;
            }

            // Fallback: treat args as directories for recursive verification
            var dirArgs = new[] { command }.Concat(cmdArgs);
            foreach (var arg in dirArgs)
            {
                var sDir = arg.Replace("\"", "");
                if (!Directory.Exists(sDir))
                {
                    serilogLogger.UserError("Directory not found: {Path}", sDir);
                    continue;
                }

                var di = new DirectoryInfo(sDir);
                Checkdir(di);
            }

            serilogLogger.Information("Done:  Time = {Time}", sw.Elapsed.TotalSeconds);
            return 0;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Unhandled exception in CHDSharp");
            return 3;
        }
        finally
        {
            Log.CloseAndFlush();
            WaitForExitIfDoubleClicked();
        }
    }

    /// <summary>
    ///     Verifies a child (differential) CHD file against its parent.
    ///     Opens the child with its parent, reads sample hunks, and runs
    ///     <see
    ///         cref="Chd.CheckFileWithParent(string, string?, IProgress{CHDSharp.Models.ChdProgress}?, System.Threading.CancellationToken)" />
    ///     .
    /// </summary>
    /// <param name="childPath">Path to the child CHD file.</param>
    /// <param name="parentPath">Path to the parent CHD file.</param>
    private static void ParentTest(string childPath, string parentPath)
    {
        var log = Log.Logger;
        log.Information("Child:  {Name}", Path.GetFileName(childPath));
        log.Information("Parent: {Name}", Path.GetFileName(parentPath));

        var err = ChdFile.Open(childPath, parentPath, out var chd);
        if (err != ChdError.Chderrnone)
        {
            log.Warning("  Open(child, parent) => {Error}", err);
            return;
        }

        using (chd)
        {
            if (chd != null)
            {
                log.Information("  Opened {Info}", chd.ToString());
                log.Information(
                    "  IsChild={IsChild}, Metadata entries={Count}",
                    chd.IsChild,
                    chd.Metadata.Count
                );
                foreach (var meta in chd.Metadata)
                    log.Information("    {Meta}", meta.ToString());

                var hbuf = new byte[chd.HunkBytes];
                var probes =
                    chd.HunkCount <= 1
                        ? new uint[] { 0 }
                        : new uint[] { 0, chd.HunkCount / 2, chd.HunkCount - 1 };
                foreach (var h in probes)
                {
                    err = chd.ReadHunk(h, hbuf);
                    log.Information("  ReadHunk({Hunk}) => {Error}", h, err);
                    if (err != ChdError.Chderrnone)
                        return;
                }
            }
        }

        var result = Chd.CheckFileWithParent(childPath, parentPath);
        log.Information(
            "  CheckFileWithParent => {Error}  (V{Version}, sha1={Sha1})",
            result.Error,
            result.Version,
            result.Sha1Hex
        );

        var noParent = ChdFile.Open(childPath, out var tmp);
        tmp?.Dispose();
        log.Information(
            "  Open(child, no parent) => {Error}  (expected CHDERR_REQUIRES_PARENT if this is a child)",
            noParent
        );
    }

    /// <summary>
    ///     Verifies all CHD files listed in a text file (one path per line).
    ///     Each file is fully decompressed and verified using
    ///     <see
    ///         cref="Chd.CheckFile(Stream, string, bool, IProgress{CHDSharp.Models.ChdProgress}?, System.Threading.CancellationToken)" />
    ///     .
    /// </summary>
    /// <param name="listFile">Path to a text file containing one CHD path per line.</param>
    private static void VerifyList(string listFile)
    {
        var log = Log.Logger;
        if (string.IsNullOrWhiteSpace(listFile))
        {
            log.UserError("list requires a text file of .chd paths");
            return;
        }

        string[] lines;
        try
        {
            lines = File.ReadAllLines(listFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            log.UserError("Cannot read list file {Path}: {Message}", listFile, ex.Message);
            return;
        }

        int pass = 0,
            fail = 0,
            skip = 0;
        var failures = new List<string>();

        foreach (var raw in lines)
        {
            var path = raw.Trim().Trim('"');
            if (path.Length == 0)
                continue;

            var name = Path.GetFileName(path);
            if (!File.Exists(path))
            {
                log.Information("[SKIP] {Name}  (not found)", name);
                skip++;
                continue;
            }

            var fileSw = Stopwatch.StartNew();
            ChdResult result;
            var lastPercent = -1;
            try
            {
                using Stream s = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    128 * 4096
                );
                var progress = new Progress<ChdProgress>(p =>
                {
                    var pct = (int)p.Percent / 10 * 10;
                    var prev = Interlocked.Exchange(ref lastPercent, pct);
                    if (pct != prev)
                        log.Information(
                            "   {Pct,3}% {Name}  ({Bytes:N0} / {Total:N0} bytes, {Elapsed:N1}s)",
                            pct,
                            name,
                            p.BytesProcessed,
                            p.TotalBytes,
                            p.Elapsed.TotalSeconds
                        );
                });
                result = Chd.CheckFile(s, name, true, progress);
            }
            catch (Exception ex)
            {
                result = new ChdResult(ChdError.Chderrdecompressionerror, null, null, null);
                log.Warning("       exception ({Type}): {Message}", ex.GetType().Name, ex.Message);
            }

            fileSw.Stop();

            if (result.IsSuccess)
            {
                log.Information(
                    "[PASS] V{Version} {Name}  sha1={Sha1}  ({Time:N1}s)",
                    result.Version,
                    name,
                    result.Sha1Hex,
                    fileSw.Elapsed.TotalSeconds
                );
                pass++;
            }
            else
            {
                log.Information(
                    "[FAIL] {Name}  {Result}  ({Time:N1}s)",
                    name,
                    result.Error,
                    fileSw.Elapsed.TotalSeconds
                );
                failures.Add($"{name}: {result.Error.GetMessage()}");
                fail++;
            }
        }

        log.Information("");
        log.Information(
            "==== Summary: {Pass} passed, {Fail} failed, {Skip} skipped, {Total} total ====",
            pass,
            fail,
            skip,
            pass + fail + skip
        );
        foreach (var f in failures)
            log.Information("  FAIL: {Failure}", f);
    }

    /// <summary>
    ///     Performs a random-access read test on a single CHD file.
    ///     Reads sample hunks (first, middle, last) and computes the full-image raw SHA1 and MD5
    ///     to compare against the hashes stored in the CHD header.
    /// </summary>
    /// <param name="file">Path to the CHD file to test.</param>
    private static void RandomAccessTest(string file)
    {
        var log = Log.Logger;
        var err = ChdFile.Open(file, out var chd);
        if (err != ChdError.Chderrnone)
        {
            log.Warning("Open failed: {Error}", err);
            return;
        }

        using (chd)
        {
            if (chd == null)
                return;

            log.Information("Opened {Info}", chd.ToString());
            log.Information(
                "  IsChild={IsChild}, Metadata entries={Count}",
                chd.IsChild,
                chd.Metadata.Count
            );
            foreach (var meta in chd.Metadata)
                log.Information("    {Meta}", meta.ToString());

            var hbuf = new byte[chd.HunkBytes];
            var probes =
                chd.HunkCount <= 1
                    ? new uint[] { 0 }
                    : new uint[] { 0, chd.HunkCount / 2, chd.HunkCount - 1 };
            foreach (var h in probes)
            {
                err = chd.ReadHunk(h, hbuf);
                log.Information("  ReadHunk({Hunk}) => {Error}", h, err);
                if (err != ChdError.Chderrnone)
                    return;
            }

            var expectedSha1 = chd.RawSha1;
            var expectedMd5 = chd.Md5;
            var haveSha1 = !Util.IsAllZeroArray(expectedSha1);
            var haveMd5 = !Util.IsAllZeroArray(expectedMd5);

            if (!haveSha1 && !haveMd5)
            {
                log.Information(
                    "  No raw-data hash stored in header; skipping full-image validation."
                );
                return;
            }

            using var sha1 = haveSha1 ? SHA1.Create() : null;
            using var md5 = haveMd5 ? MD5.Create() : null;
            var buf = new byte[chd.HunkBytes];
            var remaining = chd.TotalBytes;
            ulong offset = 0;
            while (remaining > 0)
            {
                var chunk = (int)Math.Min((ulong)buf.Length, remaining);
                err = chd.Read(offset, buf, 0, chunk);
                if (err != ChdError.Chderrnone)
                {
                    log.Warning("  Read(offset={Offset}) => {Error}", offset, err);
                    return;
                }

                sha1?.TransformBlock(buf, 0, chunk, null, 0);
                md5?.TransformBlock(buf, 0, chunk, null, 0);
                offset += (ulong)chunk;
                remaining -= (ulong)chunk;
            }

            sha1?.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            md5?.TransformFinalBlock(Array.Empty<byte>(), 0, 0);

            if (haveSha1)
            {
                var match = sha1 is { Hash: not null } && ByteEquals(sha1.Hash, expectedSha1);
                log.Information(
                    "  Full-image raw SHA1 {Result} header raw SHA1",
                    match ? "MATCHES" : "DIFFERS from"
                );
                if (sha1 is { Hash: not null })
                    log.Information("    computed: {Hash}", Util.ToHex(sha1.Hash));
                log.Information("    header:   {Hash}", Util.ToHex(expectedSha1));
            }

            if (haveMd5)
            {
                var match = md5 is { Hash: not null } && ByteEquals(md5.Hash, expectedMd5);
                log.Information(
                    "  Full-image MD5 {Result} header MD5",
                    match ? "MATCHES" : "DIFFERS from"
                );
                if (md5 is { Hash: not null })
                    log.Information("    computed: {Hash}", Util.ToHex(md5.Hash));
                log.Information("    header:   {Hash}", Util.ToHex(expectedMd5));
            }
        }
    }

    /// <summary>
    ///     Compares two byte arrays for equality.
    /// </summary>
    /// <param name="a">The first byte array.</param>
    /// <param name="b">The second byte array.</param>
    /// <returns><c>true</c> if the arrays have identical length and content; otherwise <c>false</c>.</returns>
    private static bool ByteEquals(byte[]? a, byte[]? b)
    {
        if (a == null && b == null)
            return true;
        if (a == null || b == null)
            return false;
        if (a.Length != b.Length)
            return false;

        for (var i = 0; i < a.Length; i++)
            if (a[i] != b[i])
                return false;

        return true;
    }

    /// <summary>
    ///     Recursively scans a directory for <c>*.chd</c> files and runs
    ///     <see
    ///         cref="Chd.CheckFile(Stream, string, bool, IProgress{CHDSharp.Models.ChdProgress}?, System.Threading.CancellationToken)" />
    ///     on each one found.
    /// </summary>
    /// <param name="di">The directory to scan.</param>
    private static void Checkdir(DirectoryInfo di)
    {
        FileInfo[] fi;
        try
        {
            fi = di.GetFiles(
                    "*.chd",
                    new EnumerationOptions
                    {
                        IgnoreInaccessible = true,
                        RecurseSubdirectories = false,
                        AttributesToSkip = FileAttributes.ReparsePoint
                    }
                )
                .Where(f => f.Extension.Equals(".chd", StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }
        catch (UnauthorizedAccessException ex)
        {
            Log.Logger.Warning("Access denied listing {Dir}: {Message}", di.FullName, ex.Message);
            return;
        }
        catch (DirectoryNotFoundException ex)
        {
            Log.Logger.Debug(ex, "Directory not found during scan: {Dir}", di.FullName);
            return;
        }

        foreach (var f in fi)
            try
            {
                var lastPercent = -1;
                using Stream s = new FileStream(
                    f.FullName,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    128 * 4096
                );
                var progress = new Progress<ChdProgress>(p =>
                {
                    var pct = (int)p.Percent / 10 * 10;
                    var prev = Interlocked.Exchange(ref lastPercent, pct);
                    if (pct != prev)
                        Log.Logger.Information(
                            "   {Pct,3}% {Name}  ({Bytes:N0} / {Total:N0} bytes, {Elapsed:N1}s)",
                            pct,
                            f.Name,
                            p.BytesProcessed,
                            p.TotalBytes,
                            p.Elapsed.TotalSeconds
                        );
                });
                Chd.CheckFile(s, f.Name, true, progress);
            }
            catch (Exception ex)
            {
                Log.Logger.Warning("[FAIL] {Name}: {Message}", f.Name, ex.Message);
            }

        DirectoryInfo[] arrdi;
        try
        {
            arrdi = di.GetDirectories();
        }
        catch (UnauthorizedAccessException ex)
        {
            Log.Logger.Warning(
                "Access denied listing subdirs of {Dir}: {Message}",
                di.FullName,
                ex.Message
            );
            return;
        }

        foreach (var d in arrdi)
            Checkdir(d);
    }

    /// <summary>
    ///     Opens a CHD file and prints its table of contents (track layout) to the console.
    /// </summary>
    /// <param name="file">Path to the CHD file.</param>
    private static void TocTest(string file)
    {
        var log = Log.Logger;
        var err = ChdFile.Open(file, out var chd);
        if (err != ChdError.Chderrnone)
        {
            log.Warning("Open failed: {Error}", err);
            return;
        }

        using (chd)
        {
            if (chd == null)
                return;

            log.Information("{Toc}", chd.ExportToc());
        }
    }

    /// <summary>
    ///     Opens a CD CHD file and generates a CUE sheet, printing it to the console.
    /// </summary>
    /// <param name="file">Path to the CHD file.</param>
    /// <param name="binFileName">
    ///     Optional target bin file name for the CUE sheet. Defaults to the CHD filename with a .bin
    ///     extension.
    /// </param>
    private static void CueTest(string file, string? binFileName)
    {
        var log = Log.Logger;
        var err = ChdFile.Open(file, out var chd);
        if (err != ChdError.Chderrnone)
        {
            log.Warning("Open failed: {Error}", err);
            return;
        }

        using (chd)
        {
            if (chd == null)
                return;

            binFileName ??= Path.GetFileNameWithoutExtension(file) + ".bin";
            try
            {
                log.Information("{Cue}", chd.GenerateCueSheet(binFileName));
            }
            catch (InvalidOperationException ex)
            {
                log.Warning("CUE generation failed: {Message}", ex.Message);
            }
        }
    }

    /// <summary>
    ///     Opens a CHD file and classifies its media type (cd, dvd, hdd, or gd-rom).
    ///     Prints the classification to the console.
    /// </summary>
    /// <param name="file">Path to the CHD file.</param>
    private static void ClassifyTest(string file)
    {
        var log = Log.Logger;
        var err = Chd.Classify(file, out var classification);
        if (err != ChdError.Chderrnone)
        {
            log.Warning("Classify failed: {Error}", err);
            return;
        }

        log.Information(
            "{File}: {Classification}",
            Path.GetFileName(file),
            classification ?? "unknown/raw"
        );
    }

    /// <summary>
    ///     Creates a CHD from a raw binary file and verifies the result with a deep
    ///     CHDSharpLib check.
    /// </summary>
    /// <param name="inputPath">Path to the raw input file.</param>
    /// <param name="outputPath">Path of the output .chd file.</param>
    /// <param name="options">Optional <c>-c</c> codec list, <c>-hs</c> hunk size and <c>-us</c> unit size arguments.</param>
    private static bool CreateRawTest(string inputPath, string outputPath, string[] options)
    {
        var log = Log.Logger;
        if (!File.Exists(inputPath))
        {
            log.UserError("--create: input file not found: {Path}", inputPath);
            return false;
        }

        var hunkBytes = 4096u;
        var unitBytes = 512u;
        string? codecs = null;
        string? parentPath = null;
        var verbose = false;
        var dvd = false;
        var force = false;
        int? taskCount = null;
        int? templateId = null;
        long? inputStartBytes = null;
        long? inputLengthBytes = null;
        long? inputStartHunk = null;
        long? inputLengthHunks = null;
        long? inputStartFrame = null;
        long? inputLengthFrames = null;
        if (
            !TryParseOptions(
                options,
                ref hunkBytes,
                ref unitBytes,
                ref codecs,
                ref parentPath,
                ref verbose,
                ref taskCount,
                ref dvd,
                ref templateId,
                ref inputStartBytes,
                ref inputLengthBytes,
                ref force,
                ref inputStartHunk,
                ref inputLengthHunks,
                ref inputStartFrame,
                ref inputLengthFrames
            )
        )
            return false;

        if (File.Exists(outputPath) && !force)
        {
            Console.Error.WriteLine($"Error: file already exists ({outputPath})");
            Console.Error.WriteLine("Use --force (or -f) to force overwriting");
            log.UserError(
                "Output file already exists: {Path} (use --force to overwrite)",
                outputPath
            );
            return false;
        }

        if (templateId.HasValue)
        {
            if (dvd)
            {
                log.UserError("--create: -tp and -d are mutually exclusive");
                return false;
            }

            var tpl = HardDiskTemplates.GetTemplate(templateId.Value);
            if (unitBytes != 512u)
                log.UserError(
                    "  --unitsize/-us overridden by template {Id} (was {Old}, now {New})",
                    templateId.Value,
                    unitBytes,
                    tpl.SectorSize
                );

            if (hunkBytes != 4096u)
                log.UserError(
                    "  --hunksize/-hs overridden by template {Id} (was {Old}, now {New})",
                    templateId.Value,
                    hunkBytes,
                    Math.Max(4096u / tpl.SectorSize * tpl.SectorSize, tpl.SectorSize)
                );

            unitBytes = tpl.SectorSize;
            hunkBytes = Math.Max(4096u / tpl.SectorSize * tpl.SectorSize, tpl.SectorSize);
            log.Information(
                "  Using template {Id}: {Manufacturer} {Model} ({Cylinders}C/{Heads}H/{Sectors}S, {Size} MB)",
                templateId.Value,
                tpl.Manufacturer,
                tpl.Model,
                tpl.Cylinders,
                tpl.Heads,
                tpl.Sectors,
                tpl.TotalMb
            );
        }

        // chdman.cpp:1892 - createraw requires unitsize when no parent
        var hunkExplicit = options.Contains("--hunksize") || options.Contains("-hs") ||
                           options.Contains("--hunk-size");
        var unitExplicit = options.Contains("--unitsize") || options.Contains("-us") ||
                           options.Contains("--unit-size");
        // --dvd forces 2048-byte units (like createdvd) before hunk default/comparisons are derived.
        if (dvd)
        {
            if (unitExplicit && unitBytes != 2048u)
                log.UserError(
                    "  --unitsize/-us overridden by --dvd (was {Old}, now 2048)",
                    unitBytes
                );
            unitBytes = 2048u;
            unitExplicit = true;
        }

        if (!unitExplicit && parentPath == null)
        {
            log.UserError("createraw: unit size must be specified if no output parent is supplied (--unitsize/-us)");
            return false;
        }

        // chdman.cpp:1888-1906 parse_hunk_size + chdman.cpp:1897 unit mismatch
        ChdHeaderInfo? parentHdrRaw = null;
        if (parentPath != null)
        {
            ChdHeaderInfo? ph = null;
            var phErr = File.Exists(parentPath)
                ? Chd.ReadHeader(parentPath, out ph)
                : ChdError.Chderrfilenotfound;
            if (phErr != ChdError.Chderrnone || ph == null)
            {
                Console.Error.WriteLine(
                    $"Error: Unable to open output parent CHD '{parentPath}': {phErr.GetMessage()}");
                log.UserError(
                    "Unable to open output parent CHD '{Path}': {Error}",
                    parentPath,
                    phErr.GetMessage());
                return false;
            }

            parentHdrRaw = ph;
        }

        if (!unitExplicit && parentHdrRaw != null)
            unitBytes = parentHdrRaw.UnitBytes;

        if (parentHdrRaw != null && parentHdrRaw.UnitBytes != unitBytes)
        {
            Console.Error.WriteLine(
                $"Error: Specified unit size {unitBytes} bytes does not match output parent CHD unit size {parentHdrRaw.UnitBytes} bytes");
            log.UserError(
                "Specified unit size {Unit} bytes does not match output parent CHD unit size {ParentUnit} bytes",
                unitBytes, parentHdrRaw.UnitBytes);
            return false;
        }

        // chdman.cpp:1331 parse_hunk_size — default = max(4096/unit*unit, unit); parent inherits when omitted
        if (hunkExplicit && parentHdrRaw != null && parentHdrRaw.HunkBytes != hunkBytes)
        {
            Console.Error.WriteLine(
                $"Error: Specified hunk size {hunkBytes} bytes does not match output parent CHD hunk size {parentHdrRaw.HunkBytes} bytes");
            log.UserError(
                "Specified hunk size {Hunk} bytes does not match output parent CHD hunk size {ParentHunk} bytes",
                hunkBytes, parentHdrRaw.HunkBytes);
            return false;
        }

        if (!hunkExplicit)
        {
            if (parentHdrRaw != null && parentHdrRaw.HunkBytes != 0)
                hunkBytes = parentHdrRaw.HunkBytes;
            else
                hunkBytes = Math.Max(4096u / unitBytes * unitBytes, unitBytes);
        }

        // chdman.cpp:61 HUNK_SIZE_MIN/MAX
        if (hunkBytes < 16)
        {
            Console.Error.WriteLine("Error: Invalid hunk size (minimum 16)");
            log.UserError("Invalid hunk size {Hunk} (minimum 16)", hunkBytes);
            return false;
        }

        if (hunkBytes > 1024 * 1024)
        {
            Console.Error.WriteLine("Error: Invalid hunk size (maximum 1048576)");
            log.UserError("Invalid hunk size {Hunk} (maximum 1048576)", hunkBytes);
            return false;
        }

        // chdman.cpp:1354 granularity check
        if (hunkBytes % unitBytes != 0)
        {
            Console.Error.WriteLine($"Error: Hunk size {hunkBytes} bytes is not a whole multiple of {unitBytes}");
            log.UserError("Hunk size {Hunk} bytes is not a whole multiple of {Unit}", hunkBytes, unitBytes);
            return false;
        }

        long inputFileLength;
        try
        {
            inputFileLength = new FileInfo(inputPath).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.UserError("--create failed: {Message}", ex.Message);
            return false;
        }

        if (
            !TryResolveInputSlice(
                inputFileLength,
                hunkBytes,
                inputStartBytes,
                inputStartHunk,
                inputLengthBytes,
                inputLengthHunks,
                out var resolvedStart,
                out var resolvedLength,
                out var sliceError
            )
        )
        {
            Console.Error.WriteLine($"Error: {sliceError}");
            log.UserError("{Message}", sliceError!);
            return false;
        }

        if (resolvedLength % unitBytes != 0)
        {
            Console.Error.WriteLine(
                $"Error: Data size {BigintString((ulong)resolvedLength)} is not divisible by unit size {unitBytes}");
            log.UserError(
                "Data size {Size} is not divisible by unit size {Unit}",
                (ulong)resolvedLength,
                unitBytes);
            return false;
        }

        // -c auto: detect the platform and pick the smart codec preset (CHDlite parity).
        if (string.Equals(codecs, "auto", StringComparison.OrdinalIgnoreCase))
        {
            var detected = PlatformDetector.Detect(inputPath);
            // 2048-byte-sector images (.iso / raw DVD) use the DVD presets; CD images use the CD presets.
            var format =
                detected.Platform == DiscPlatform.Dvd
                || (
                    detected.Platform == DiscPlatform.Ps2
                    && inputPath.EndsWith(".iso", StringComparison.OrdinalIgnoreCase)
                )
                    ? "dvd"
                    : "cd";
            var preset = PlatformDetector.AutoCodecs(detected.Platform, format);
            codecs = preset != null ? string.Join(",", preset.Select(CodecTags.ToString)) : "zlib";
            log.Information("  Detected {Platform}; using codecs {Codecs}", detected, codecs);
        }

        // chdman.cpp:665 s_default_raw_compression = lzma,zlib,huff,flac (also for createdvd with input)
        codecs ??= "lzma,zlib,huff,flac";

        try
        {
            var codecTags = ChdCodecs.ParseCodecTags(codecs);
            log.Information(
                "Creating CHD: {Input} -> {Output}  (hunk {Hunk}B, unit {Unit}B, codecs {Codecs}{Parent}{Tasks})",
                Path.GetFileName(inputPath),
                outputPath,
                hunkBytes,
                unitBytes,
                string.Join(",", codecTags.Select(CodecTags.ToString)),
                parentPath != null ? $", parent {Path.GetFileName(parentPath)}" : "",
                taskCount.HasValue ? $", {taskCount} tasks" : ""
            );
            var logger = new EncodeProgressLogger(verbose);
            var encodeOptions = logger.Options;

            if (taskCount.HasValue)
                encodeOptions.TaskCount = taskCount;

            if (parentPath != null)
                encodeOptions.ParentPath = parentPath;

            if (inputStartBytes.HasValue || inputStartHunk.HasValue)
                encodeOptions.InputStartBytes = resolvedStart;

            if (inputLengthBytes.HasValue || inputLengthHunks.HasValue)
                encodeOptions.InputLengthBytes = resolvedLength;

            if (dvd)
            {
                // --dvd (createdvd parity): force 'DVD ' metadata and a 2048-byte unit size.
                encodeOptions.Metadata = [MetadataWriter.BuildDvdMetadata()];
            }
            else if (templateId.HasValue)
            {
                var tpl = HardDiskTemplates.GetTemplate(templateId.Value);
                encodeOptions.Metadata =
                [
                    MetadataWriter.BuildHardDiskMetadata(
                        tpl.Cylinders,
                        tpl.Heads,
                        tpl.Sectors,
                        tpl.SectorSize
                    )
                ];
            }

            ChdEncoder.EncodeRaw(
                inputPath,
                outputPath,
                hunkBytes,
                unitBytes,
                codecTags,
                encodeOptions
            );
            logger.LogSummary();
            log.Information("  Created {Size:N0} bytes", new FileInfo(outputPath).Length);
            VerifyResultChd(outputPath, parentPath);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException or ArgumentException)
        {
            log.UserError("--create failed: {Message}", ex.Message);
            return false;
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException)
        {
            log.Warning("--create failed: {Message}", ex.Message);
            return false;
        }
    }

    /// <summary>
    ///     Creates a blank, zero-filled hard disk CHD without reading from an input file.
    ///     Equivalent to chdman <c>createhd --size</c>.
    /// </summary>
    /// <param name="inputPath">Path of the input raw file, or <c>null</c> to create a blank image.</param>
    /// <param name="outputPath">Path of the output .chd file.</param>
    /// <param name="options">
    ///     Command-line options: <c>--size N</c> (required), <c>-chs C,H,S</c>,
    ///     <c>-ss N</c> sector size, <c>-c</c> codecs, <c>-hs</c> hunk size, <c>-us</c> unit size,
    ///     <c>-np</c> task count, <c>-v</c> verbose, <c>-op</c> output parent, <c>-isb</c> input start byte,
    ///     <c>-ib</c> input bytes, <c>-ish</c> input start hunk, <c>-ih</c> input hunks.
    /// </param>
    private static bool CreateHdTest(string? inputPath, string outputPath, string[] options)
    {
        var log = Log.Logger;

        // Parse --createhd-specific options
        ulong? sizeBytes = null;
        uint? chsCylinders = null;
        uint? chsHeads = null;
        uint? chsSectors = null;
        uint hunkBytes = 4096;
        var hunkExplicit = false;
        uint unitBytes = 512;
        var sectorSizeExplicit = false;
        string? codecs = null;
        string? outputParentPath = null;
        var verbose = false;
        var force = false;
        int? taskCount = null;
        string? identPath = null;
        int? templateId = null;
        long? inputStartBytes = null;
        long? inputLengthBytes = null;
        long? inputStartHunk = null;
        long? inputLengthHunks = null;

        var createHdSeen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < options.Length; i++)
        {
            var arg = options[i];
            // chdman.cpp:3468 Expected option, not parameter
            if (string.IsNullOrEmpty(arg) || arg[0] != '-')
            {
                log.UserError("Error: Expected option, not parameter");
                PrintCommandHelp("createhd");
                return false;
            }

            string canonical;
            bool hasParam;
            switch (arg)
            {
                case "--size" or "-s":
                    canonical = "size";
                    hasParam = true;
                    break;
                case "--chs" or "-chs":
                    canonical = "chs";
                    hasParam = true;
                    break;
                case "--template" or "-tp":
                    canonical = "template";
                    hasParam = true;
                    break;
                case "--sectorsize" or "-ss":
                    canonical = "sectorsize";
                    hasParam = true;
                    break;
                case "--compression" or "-c":
                    canonical = "compression";
                    hasParam = true;
                    break;
                case "--hunksize" or "-hs":
                    canonical = "hunksize";
                    hasParam = true;
                    break;
                case "--numprocessors" or "-np":
                    canonical = "numprocessors";
                    hasParam = true;
                    break;
                case "--ident" or "-id":
                    canonical = "ident";
                    hasParam = true;
                    break;
                case "--outputparent" or "-op":
                    canonical = "outputparent";
                    hasParam = true;
                    break;
                case "--inputstartbyte" or "-isb":
                    canonical = "inputstartbyte";
                    hasParam = true;
                    break;
                case "--inputstarthunk" or "-ish":
                    canonical = "inputstarthunk";
                    hasParam = true;
                    break;
                case "--inputbytes" or "-ib":
                    canonical = "inputbytes";
                    hasParam = true;
                    break;
                case "--inputhunks" or "-ih":
                    canonical = "inputhunks";
                    hasParam = true;
                    break;
                case "--force" or "-f":
                    canonical = "force";
                    hasParam = false;
                    break;
                case "--verbose" or "-v":
                    canonical = "verbose";
                    hasParam = false;
                    break;
                default:
                    // chdman.cpp:3509 Option not valid
                    log.UserError("Error: Option '{Option}' not valid for this command", arg);
                    PrintCommandHelp("createhd");
                    return false;
            }

            // chdman.cpp:3502 Multiple parameters of same type
            if (createHdSeen.Contains(canonical))
            {
                log.UserError("Error: Multiple parameters of the same type specified");
                PrintCommandHelp("createhd");
                return false;
            }

            if (hasParam)
            {
                if (i + 1 >= options.Length || (!string.IsNullOrEmpty(options[i + 1]) && options[i + 1][0] == '-'))
                {
                    log.UserError("Error: Option is missing parameter");
                    PrintCommandHelp("createhd");
                    return false;
                }

                var param = options[++i];
                switch (canonical)
                {
                    case "size":
                        // chdman.cpp:2035 — sscanf("%I64u"): reads leading digits only and
                        // silently ignores any trailing characters ("512K" = 512 bytes).
                        if (!TryParseScanSize(param, out var szPlain) || szPlain == 0)
                        {
                            Console.Error.WriteLine("Error: Invalid size specified");
                            log.UserError("--createhd: invalid size: {Value}", param);
                            PrintCommandHelp("createhd");
                            return false;
                        }

                        sizeBytes = szPlain;
                        break;
                    case "chs":
                        var chsParts = param.Split(',');
                        if (chsParts.Length != 3 || !uint.TryParse(chsParts[0], out var c) || c == 0 ||
                            !uint.TryParse(chsParts[1], out var h) || h == 0 ||
                            !uint.TryParse(chsParts[2], out var s) || s == 0)
                        {
                            log.UserError("createhd: invalid CHS geometry (expected C,H,S): {Value}", param);
                            return false;
                        }

                        chsCylinders = c;
                        chsHeads = h;
                        chsSectors = s;
                        break;
                    case "template":
                        if (!int.TryParse(param, CultureInfo.InvariantCulture, out var tp) || tp < 0 ||
                            tp >= HardDiskTemplates.Templates.Length)
                        {
                            log.UserError("createhd: invalid template ID (0-{Max}): {Value}",
                                HardDiskTemplates.Templates.Length - 1, param);
                            return false;
                        }

                        templateId = tp;
                        break;
                    case "sectorsize":
                        if (!TryParseSizeWithSuffix(param, out uint ss) || ss == 0)
                        {
                            log.UserError("--createhd: invalid sector size: {Value}", param);
                            return false;
                        }

                        unitBytes = ss;
                        sectorSizeExplicit = true;
                        break;
                    case "compression":
                        codecs = param;
                        break;
                    case "hunksize":
                        if (!TryParseSizeWithSuffix(param, out uint hs) || hs == 0)
                        {
                            log.UserError("createhd: invalid hunk size: {Value}", param);
                            return false;
                        }

                        hunkBytes = hs;
                        hunkExplicit = true;
                        break;
                    case "numprocessors":
                        if (!int.TryParse(param, CultureInfo.InvariantCulture, out var t) || t < 1 || t > 64)
                        {
                            log.UserError("createhd: invalid task count (1-64): {Value}", param);
                            return false;
                        }

                        taskCount = t;
                        break;
                    case "ident":
                        identPath = param;
                        break;
                    case "outputparent":
                        outputParentPath = param.Replace("\"", "");
                        break;
                    case "inputstartbyte":
                        if (!TryParseSizeWithSuffix(param, out long isb) || isb < 0)
                        {
                            log.UserError("createhd: invalid input start byte: {Value}", param);
                            return false;
                        }

                        inputStartBytes = isb;
                        break;
                    case "inputstarthunk":
                        if (!TryParseSizeWithSuffix(param, out long ish) || ish < 0)
                        {
                            log.UserError("createhd: invalid input start hunk: {Value}", param);
                            return false;
                        }

                        inputStartHunk = ish;
                        break;
                    case "inputbytes":
                        if (!TryParseSizeWithSuffix(param, out long ib) || ib <= 0)
                        {
                            log.UserError("createhd: invalid input bytes: {Value}", param);
                            return false;
                        }

                        inputLengthBytes = ib;
                        break;
                    case "inputhunks":
                        if (!TryParseSizeWithSuffix(param, out long ih) || ih <= 0)
                        {
                            log.UserError("createhd: invalid input hunks: {Value}", param);
                            return false;
                        }

                        inputLengthHunks = ih;
                        break;
                }
            }
            else
            {
                switch (canonical)
                {
                    case "force": force = true; break;
                    case "verbose": verbose = true; break;
                }
            }

            createHdSeen.Add(canonical);
        }

        // chdman.cpp:1216 Start offset cannot be specified in both bytes and hunks, etc.
        if (inputStartBytes.HasValue && inputStartHunk.HasValue)
        {
            log.UserError("Error: Start offset cannot be specified in both bytes and hunks");
            PrintCommandHelp("createhd");
            return false;
        }

        if (inputLengthBytes.HasValue && inputLengthHunks.HasValue)
        {
            log.UserError("Error: Length cannot be specified in both bytes and hunks");
            PrintCommandHelp("createhd");
            return false;
        }

        if (File.Exists(outputPath) && !force)
        {
            Console.Error.WriteLine($"Error: file already exists ({outputPath})");
            Console.Error.WriteLine("Use --force (or -f) to force overwriting");
            log.UserError(
                "Output file already exists: {Path} (use --force to overwrite)",
                outputPath
            );
            return false;
        }

        // Apply hard disk template: derive geometry/size and stamp GDDD metadata
        // chdman.cpp:1976 only rejects tp+chs and tp+ss; size+chs/template is allowed (size ignored, chs wins)
        if (templateId.HasValue)
        {
            var tpl = HardDiskTemplates.GetTemplate(templateId.Value);
            if (chsCylinders.HasValue)
            {
                Console.Error.WriteLine(
                    "Error: CHS geometry cannot be specified separately when a template is specified");
                log.UserError("CHS geometry cannot be specified separately when a template is specified");
                PrintCommandHelp("createhd");
                return false;
            }

            if (sectorSizeExplicit)
            {
                Console.Error.WriteLine(
                    "Error: Sector size cannot be specified separately when a template is specified");
                log.UserError("Sector size cannot be specified separately when a template is specified");
                PrintCommandHelp("createhd");
                return false;
            }

            // chdman allows tp+size: size is validated for sector alignment but otherwise ignored (chs wins)
            if (sizeBytes.HasValue && sizeBytes.Value % tpl.SectorSize != 0)
            {
                Console.Error.WriteLine(
                    $"Error: Data size {BigintString(sizeBytes.Value)} is not divisible by sector size {tpl.SectorSize}");
                log.UserError("Data size {Size} is not divisible by sector size {Sector}", sizeBytes.Value,
                    tpl.SectorSize);
                return false;
            }

            unitBytes = tpl.SectorSize;
            chsCylinders = tpl.Cylinders;
            chsHeads = tpl.Heads;
            chsSectors = tpl.Sectors;
            log.Information(
                "  Using template {Id}: {Manufacturer} {Model} ({Cylinders}C/{Heads}H/{Sectors}S, {Size} MB)",
                templateId.Value,
                tpl.Manufacturer,
                tpl.Model,
                tpl.Cylinders,
                tpl.Heads,
                tpl.Sectors,
                tpl.TotalMb
            );
        }

        // chdman.cpp:1980/1998/2012/2016 parent + hunk handling (parse_hunk_size)
        ChdHeaderInfo? parentHdrHd = null;
        if (
            outputParentPath != null
            && !TryReadParentHeader("createhd", outputParentPath, out parentHdrHd)
        )
            return false;

        if (outputParentPath != null)
        {
            if (templateId.HasValue)
            {
                Console.Error.WriteLine("Error: Template cannot be used when a parent CHD is supplied");
                log.UserError("Template cannot be used when a parent CHD is supplied");
                PrintCommandHelp("createhd");
                return false;
            }

            if (chsCylinders.HasValue)
            {
                Console.Error.WriteLine("Error: CHS geometry cannot be specified when a parent CHD is supplied");
                log.UserError("CHS geometry cannot be specified when a parent CHD is supplied");
                PrintCommandHelp("createhd");
                return false;
            }
        }

        if (parentHdrHd != null)
        {
            if (sectorSizeExplicit && unitBytes != parentHdrHd.UnitBytes)
            {
                Console.Error.WriteLine(
                    $"Error: Sector size {unitBytes} bytes does not match output parent CHD sector size {parentHdrHd.UnitBytes} bytes");
                log.UserError(
                    "Sector size {Sector} bytes does not match output parent CHD sector size {ParentSector} bytes",
                    unitBytes, parentHdrHd.UnitBytes);
                return false;
            }

            if (!sectorSizeExplicit)
                unitBytes = parentHdrHd.UnitBytes;
        }

        if (hunkExplicit && parentHdrHd != null && parentHdrHd.HunkBytes != hunkBytes)
        {
            Console.Error.WriteLine(
                $"Error: Specified hunk size {hunkBytes} bytes does not match output parent CHD hunk size {parentHdrHd.HunkBytes} bytes");
            log.UserError(
                "Specified hunk size {Hunk} bytes does not match output parent CHD hunk size {ParentHunk} bytes",
                hunkBytes, parentHdrHd.HunkBytes);
            return false;
        }

        if (!hunkExplicit)
        {
            if (parentHdrHd != null)
                hunkBytes = parentHdrHd.HunkBytes;
            else
                hunkBytes = Math.Max(4096u / unitBytes * unitBytes, unitBytes);
        }

        if (hunkBytes < 16)
        {
            Console.Error.WriteLine("Error: Invalid hunk size (minimum 16)");
            log.UserError("Invalid hunk size {Hunk} (minimum 16)", hunkBytes);
            return false;
        }

        if (hunkBytes > 1024 * 1024)
        {
            Console.Error.WriteLine("Error: Invalid hunk size (maximum 1048576)");
            log.UserError("Invalid hunk size {Hunk} (maximum 1048576)", hunkBytes);
            return false;
        }

        if (hunkBytes % unitBytes != 0)
        {
            Console.Error.WriteLine($"Error: Hunk size {hunkBytes} bytes is not a whole multiple of {unitBytes}");
            log.UserError("Hunk size {Hunk} bytes is not a whole multiple of {Unit}", hunkBytes, unitBytes);
            return false;
        }

        // Validate required options — allow blank child with parent to inherit geometry (chdman defers check until after parent GDDD fallback)
        if (!sizeBytes.HasValue && !chsCylinders.HasValue && inputPath == null && outputParentPath == null)
        {
            log.UserError("createhd: requires --size N, -chs C,H,S, -tp ID, or --input <file>");
            return false;
        }

        if (
            inputPath == null
            && (
                inputStartBytes.HasValue
                || inputStartHunk.HasValue
                || inputLengthBytes.HasValue
                || inputLengthHunks.HasValue
            )
        )
        {
            Console.Error.WriteLine(
                "Error: Input start/length cannot be specified when no input file is supplied");
            log.UserError(
                "Input start/length cannot be specified when no input file is supplied");
            return false;
        }

        // If --input is provided, convert raw input to CHD
        if (inputPath != null)
        {
            if (!File.Exists(inputPath))
            {
                log.UserError("createhd: input file not found: {Path}", inputPath);
                return false;
            }

            if (sizeBytes.HasValue)
            {
                // chdman.cpp:2027 — "Size cannot be specified when an input file is supplied"
                log.UserError("createhd: --input cannot be combined with --size");
                return false;
            }

            try
            {
                // chdman.cpp:2044 s_default_hd_compression = lzma,zlib,huff,flac for input, s_no_compression for blank
                var codecTags = ChdCodecs.ParseCodecTags(codecs ?? "lzma,zlib,huff,flac");
                log.Information(
                    "Converting raw HD to CHD: {Input} -> {Output} (codecs {Codecs})",
                    inputPath,
                    outputPath,
                    string.Join(",", codecTags.Select(CodecTags.ToString))
                );
                var encodeOptions = new ChdEncodeOptions();
                if (outputParentPath != null)
                    encodeOptions.ParentPath = outputParentPath;

                long fiLen;
                try
                {
                    fiLen = new FileInfo(inputPath).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    log.UserError("createhd failed: {Message}", ex.Message);
                    return false;
                }

                if (
                    !TryResolveInputSlice(
                        fiLen,
                        hunkBytes,
                        inputStartBytes,
                        inputStartHunk,
                        inputLengthBytes,
                        inputLengthHunks,
                        out var resolvedStart,
                        out var resolvedLength,
                        out var sliceError
                    )
                )
                {
                    Console.Error.WriteLine($"Error: {sliceError}");
                    log.UserError("{Message}", sliceError!);
                    return false;
                }

                if (inputStartBytes.HasValue || inputStartHunk.HasValue)
                    encodeOptions.InputStartBytes = resolvedStart;

                if (inputLengthBytes.HasValue || inputLengthHunks.HasValue)
                    encodeOptions.InputLengthBytes = resolvedLength;

                if (taskCount.HasValue)
                    encodeOptions.TaskCount = taskCount;

                // chdman.cpp:2052-2096 - IDENT prefill from parent + explicit file, parent GDDD fallback, filesize%sector, guess_chs
                var inputFilesize = (ulong)resolvedLength;
                if (inputFilesize == 0)
                {
                    Console.Error.WriteLine("Error: Input image contains no data (0 bytes)");
                    log.UserError("Input image contains no data (0 bytes)");
                    return false;
                }

                byte[]? inputIdentData = null;
                uint? identCyl = null;
                uint? identHeads = null;
                uint? identSectors = null;
                // 2054: identdata from parent if opened (no error if missing)
                if (identPath == null && TryGetParentIdent(outputParentPath, out var parentIdentRawInput))
                {
                    inputIdentData = parentIdentRawInput;
                    if (inputIdentData!.Length >= 14)
                    {
                        var pc = (uint)(inputIdentData[2] | (inputIdentData[3] << 8));
                        var ph = (uint)(inputIdentData[6] | (inputIdentData[7] << 8));
                        var ps = (uint)(inputIdentData[12] | (inputIdentData[13] << 8));
                        if ((ulong)pc * ph * ps >= 16_514_064UL)
                            pc = 0;
                        if (pc != 0)
                        {
                            identCyl = pc;
                            identHeads = ph;
                            identSectors = ps;
                        }
                    }
                }

                if (identPath != null)
                {
                    if (!File.Exists(identPath))
                    {
                        Console.Error.WriteLine($"Error: Ident file '{identPath}' not found");
                        log.UserError("createhd: ident file not found: {Path}", identPath);
                        return false;
                    }

                    try
                    {
                        var fileData = File.ReadAllBytes(identPath);
                        if (fileData.Length < 14)
                        {
                            Console.Error.WriteLine($"Error: Ident file '{identPath}' is invalid (too short)");
                            log.UserError("Ident file '{Path}' is invalid (too short)", identPath);
                            return false;
                        }

                        inputIdentData = fileData;
                        var ic = (uint)(inputIdentData[2] | (inputIdentData[3] << 8));
                        var ih = (uint)(inputIdentData[6] | (inputIdentData[7] << 8));
                        var isect = (uint)(inputIdentData[12] | (inputIdentData[13] << 8));
                        if ((ulong)ic * ih * isect >= 16_514_064UL)
                            ic = 0;
                        if (ic != 0)
                        {
                            identCyl = ic;
                            identHeads = ih;
                            identSectors = isect;
                        }
                        else
                        {
                            identCyl = null;
                            identHeads = null;
                            identSectors = null;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Console.Error.WriteLine($"Error reading ident file ({identPath}): {ex.Message}");
                        log.Warning("createhd: cannot read ident file: {Message}", ex.Message);
                        return false;
                    }
                }

                // 2076: if cylinders==0 && parent opened, read GDDD from parent (overwrites CHS and sector_size)
                // chdman priority: ident > explicit CHS/template > parent GDDD > guess_chs
                var finalCyl = identCyl;
                var finalHeads = identHeads;
                var finalSectors = identSectors;
                var finalSectorSize = unitBytes;
                if (!finalCyl.HasValue && chsCylinders.HasValue)
                {
                    finalCyl = chsCylinders;
                    finalHeads = chsHeads;
                    finalSectors = chsSectors;
                }

                if (!finalCyl.HasValue && parentHdrHd != null)
                {
                    if (!TryGetParentGddd(outputParentPath, out var pcyl, out var pheads, out var psecs, out var pbps,
                            out var gErr))
                    {
                        Console.Error.WriteLine($"Error: {gErr}");
                        log.Warning("{Message}", gErr);
                        return false;
                    }

                    finalCyl = pcyl;
                    finalHeads = pheads;
                    finalSectors = psecs;
                    if (pbps != finalSectorSize)
                    {
                        finalSectorSize = pbps;
                        unitBytes = pbps;
                    }
                }

                // 2087: validate Data size % sector_size
                if (inputFilesize % finalSectorSize != 0)
                {
                    Console.Error.WriteLine(
                        $"Error: Data size {BigintString(inputFilesize)} is not divisible by sector size {finalSectorSize}");
                    log.UserError("Data size {Size} is not divisible by sector size {Sector}", inputFilesize,
                        finalSectorSize);
                    return false;
                }

                // 2091: if cylinders==0 guess_chs (even for input file)
                var needGuess = !finalCyl.HasValue || finalCyl.Value == 0;
                uint totalCyl,
                    totalHeads,
                    totalSectors;
                if (needGuess)
                {
                    var geo = MetadataWriter.GuessChs(inputFilesize, finalSectorSize);
                    totalCyl = geo.Cylinders;
                    totalHeads = geo.Heads;
                    totalSectors = geo.Sectors;
                    encodeOptions.Metadata ??= new List<MetadataEntry>();
                    var glist = (List<MetadataEntry>)encodeOptions.Metadata;
                    if (glist.All(e => e.Tag != MetadataWriter.HardDiskMetadataTag))
                        glist.Add(MetadataWriter.BuildHardDiskMetadata(totalCyl, totalHeads, totalSectors,
                            finalSectorSize));
                }
                else
                {
                    totalCyl = finalCyl!.Value;
                    totalHeads = finalHeads!.Value;
                    totalSectors = finalSectors!.Value;
                    encodeOptions.Metadata ??= new List<MetadataEntry>();
                    var glist = (List<MetadataEntry>)encodeOptions.Metadata;
                    if (glist.All(e => e.Tag != MetadataWriter.HardDiskMetadataTag))
                        glist.Add(MetadataWriter.BuildHardDiskMetadata(totalCyl, totalHeads, totalSectors,
                            finalSectorSize));
                }

                // chdman.cpp:2131 — the CHD logical size is exactly
                // cylinders*heads*sectors*sector_size (guess_chs rounds the input UP; explicit
                // CHS/IDENT/parent geometry can also produce a size larger than the input)
                encodeOptions.LogicalLengthBytes =
                    (long)((ulong)totalCyl * totalHeads * totalSectors * finalSectorSize);

                // Ensure GDDD exists (if guess added, already; if explicit CHS, added; otherwise fallback)
                if (encodeOptions.Metadata == null ||
                    ((List<MetadataEntry>)encodeOptions.Metadata).All(e => e.Tag != MetadataWriter.HardDiskMetadataTag))
                {
                    encodeOptions.Metadata ??= new List<MetadataEntry>();
                    ((List<MetadataEntry>)encodeOptions.Metadata).Add(
                        MetadataWriter.BuildHardDiskMetadata(inputFilesize, finalSectorSize));
                }

                // chdman writes GDDD then IDNT (if identdata non-empty, after GDDD)
                if (inputIdentData != null)
                {
                    MetadataEntry identEntry;
                    if (inputIdentData.Length == 512)
                    {
                        identEntry = MetadataWriter.BuildIdentMetadata(inputIdentData);
                    }
                    else
                    {
                        var padded = new byte[512];
                        Array.Copy(inputIdentData, padded, Math.Min(inputIdentData.Length, 512));
                        identEntry = MetadataWriter.BuildIdentMetadata(padded);
                    }

                    encodeOptions.Metadata ??= new List<MetadataEntry>();
                    ((List<MetadataEntry>)encodeOptions.Metadata).Add(identEntry);
                }

                ChdEncoder.EncodeRaw(
                    inputPath,
                    outputPath,
                    hunkBytes,
                    unitBytes,
                    codecTags,
                    encodeOptions
                );
                log.Information("  Created {Size:N0} bytes", new FileInfo(outputPath).Length);
                VerifyResultChd(outputPath, outputParentPath);
                return true;
            }
            catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException or ArgumentException)
            {
                log.UserError("createhd failed: {Message}", ex.Message);
                return false;
            }
            catch (Exception ex)
                when (ex is IOException or UnauthorizedAccessException)
            {
                log.Warning("createhd failed: {Message}", ex.Message);
                return false;
            }
        }

        // Calculate size from CHS if provided — chdman.cpp:2087-2096
        // chdman allows size+chs (size validated for alignment but otherwise ignored; chs wins)
        if (chsCylinders.HasValue && chsHeads.HasValue && chsSectors.HasValue)
        {
            ulong chsSize;
            try
            {
                chsSize = checked(
                    chsCylinders.Value * (ulong)chsHeads.Value * chsSectors.Value * unitBytes
                );
            }
            catch (OverflowException)
            {
                log.UserError(
                    "createhd: CHS geometry produces a size exceeding ulong.MaxValue; reduce C/H/S values"
                );
                return false;
            }

            if (chsSize == 0)
            {
                log.UserError("createhd: CHS geometry produces zero-byte image");
                return false;
            }

            if (sizeBytes.HasValue)
            {
                if (sizeBytes.Value % unitBytes != 0)
                {
                    // chdman.cpp:2088 prints big_int_string(input_end - input_start), which is 0
                    // for a blank image (no input file) — not the parsed --size value.
                    Console.Error.WriteLine(
                        $"Error: Data size {BigintString(0)} is not divisible by sector size {unitBytes}");
                    log.UserError("Data size {Size} is not divisible by sector size {Sector}", 0,
                        unitBytes);
                    return false;
                }

                if (sizeBytes.Value != chsSize)
                    log.Information(
                        "  Note: --size {Size} differs from CHS size {ChsSize}; using CHS geometry (chdman parity)",
                        sizeBytes.Value, chsSize);
            }

            sizeBytes = chsSize;
        }

        // chdman.cpp:2087 — validate size alignment (blank case: filesize % sector_size)
        if (sizeBytes.HasValue && sizeBytes.Value % unitBytes != 0)
        {
            // chdman prints big_int_string(input_end - input_start) = 0 for a blank image
            Console.Error.WriteLine(
                $"Error: Data size {BigintString(0)} is not divisible by sector size {unitBytes}");
            log.UserError("Data size {Size} is not divisible by sector size {Sector}", 0, unitBytes);
            return false;
        }

        // chdman.cpp:2046 — blank hard disk images must be uncompressed
        if (codecs != null && !string.Equals(codecs, "none", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("Error: Blank hard disk images must be uncompressed");
            log.UserError("Blank hard disk images must be uncompressed");
            return false;
        }

        codecs ??= "none";

        // chdman.cpp:2052-2091 — IDENT prefill from parent + explicit file, parent GDDD fallback, filesize%sector, guess_chs
        byte[]? identData = null;
        // 2054: identdata from parent if opened
        if (identPath == null && TryGetParentIdent(outputParentPath, out var parentIdentRawBlank))
        {
            identData = parentIdentRawBlank;
            if (identData!.Length >= 14)
            {
                var pc = (uint)(identData[2] | (identData[3] << 8));
                var ph = (uint)(identData[6] | (identData[7] << 8));
                var ps = (uint)(identData[12] | (identData[13] << 8));
                if ((ulong)pc * ph * ps >= 16_514_064UL)
                    pc = 0;
                if (pc != 0)
                {
                    chsCylinders = pc;
                    chsHeads = ph;
                    chsSectors = ps;
                }
                else
                {
                    chsCylinders = null;
                    chsHeads = null;
                    chsSectors = null;
                }
            }
        }

        if (identPath != null)
        {
            if (!File.Exists(identPath))
            {
                Console.Error.WriteLine($"Error: Ident file '{identPath}' not found");
                log.UserError("--createhd: ident file not found: {Path}", identPath);
                return false;
            }

            try
            {
                var fileData = File.ReadAllBytes(identPath);
                if (fileData.Length < 14)
                {
                    Console.Error.WriteLine($"Error: Ident file '{identPath}' is invalid (too short)");
                    log.UserError("--createhd: ident file is invalid (too short, need >=14 bytes, got {Size})",
                        fileData.Length);
                    return false;
                }

                identData = fileData;
                var idCyl = (uint)(identData[2] | (identData[3] << 8));
                var idHeads = (uint)(identData[6] | (identData[7] << 8));
                var idSectors = (uint)(identData[12] | (identData[13] << 8));
                if ((ulong)idCyl * idHeads * idSectors >= 16_514_064UL)
                    idCyl = 0;
                if (idCyl != 0)
                {
                    chsCylinders = idCyl;
                    chsHeads = idHeads;
                    chsSectors = idSectors;
                }
                else
                {
                    chsCylinders = null;
                    chsHeads = null;
                    chsSectors = null;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Error reading ident file ({identPath}): {ex.Message}");
                log.Warning("--createhd: cannot read ident file: {Message}", ex.Message);
                return false;
            }
        }

        // 2076: if cylinders==0 && parent opened, read GDDD from parent
        if (!chsCylinders.HasValue && parentHdrHd != null)
        {
            if (!TryGetParentGddd(outputParentPath, out var pcyl, out var pheads, out var psecs, out var pbps,
                    out var gErr))
            {
                Console.Error.WriteLine($"Error: {gErr}");
                log.Warning("{Message}", gErr);
                return false;
            }

            chsCylinders = pcyl;
            chsHeads = pheads;
            chsSectors = psecs;
            if (pbps != unitBytes)
            {
                unitBytes = pbps;
                // re-validate hunk%unit after sector change (chdman doesn't re-validate but we ensure)
                if (hunkBytes % unitBytes != 0)
                {
                    Console.Error.WriteLine(
                        $"Error: Hunk size {hunkBytes} bytes is not a whole multiple of {unitBytes}");
                    log.UserError("Hunk size {Hunk} bytes is not a whole multiple of {Unit}", hunkBytes, unitBytes);
                    return false;
                }
            }
        }

        // 2087: validate Data size % sector_size for blank (filesize = sizeBytes if provided else 0)
        // chdman prints big_int_string(input_end - input_start) = 0 for a blank image
        var blankFilesize = sizeBytes ?? 0UL;
        if (sizeBytes.HasValue && blankFilesize % unitBytes != 0)
        {
            Console.Error.WriteLine(
                $"Error: Data size {BigintString(0)} is not divisible by sector size {unitBytes}");
            log.UserError("Data size {Size} is not divisible by sector size {Sector}", 0, unitBytes);
            return false;
        }

        // 2091-2094: if cylinders==0 handle blank guess/length check
        if (!chsCylinders.HasValue)
        {
            if (!sizeBytes.HasValue)
            {
                Console.Error.WriteLine(
                    "Error: Length or CHS geometry must be specified when creating a blank hard disk image");
                log.UserError("Length or CHS geometry must be specified when creating a blank hard disk image");
                return false;
            }

            // chdman would guess_chs here using filesize and sector_size; for blank with size but no CHS,
            // we leave chsCylinders null and let CreateBlank guess via BuildHardDiskMetadata; no error needed.
            // However if sizeBytes==0 (should not happen) then guess would fail
            if (blankFilesize == 0)
            {
                Console.Error.WriteLine("Error: Can't guess CHS values because there is no input file");
                log.UserError("Can't guess CHS values because there is no input file");
                return false;
            }
        }

        try
        {
            var codecTags = ChdCodecs.ParseCodecTags(codecs);
            var logSize = sizeBytes ?? (chsCylinders.HasValue
                ? (ulong)chsCylinders.Value * chsHeads!.Value * chsSectors!.Value * unitBytes
                : 0);
            log.Information(
                "Creating blank HD CHD: {Output}  (size {Size:N0}B, hunk {Hunk}B, unit {Unit}B, codecs {Codecs}{Chs}{Tasks})",
                outputPath,
                logSize,
                hunkBytes,
                unitBytes,
                string.Join(",", codecTags.Select(CodecTags.ToString)),
                chsCylinders.HasValue ? $", CHS {chsCylinders},{chsHeads},{chsSectors}" : "",
                taskCount.HasValue ? $", {taskCount} tasks" : ""
            );

            var logger = new EncodeProgressLogger(verbose);
            var encodeOptions = logger.Options;

            if (taskCount.HasValue)
                encodeOptions.TaskCount = taskCount;

            if (outputParentPath != null)
                encodeOptions.ParentPath = outputParentPath;

            if (inputStartBytes.HasValue)
                encodeOptions.InputStartBytes = inputStartBytes.Value;
            else if (inputStartHunk.HasValue)
                encodeOptions.InputStartBytes = inputStartHunk.Value * hunkBytes;

            if (inputLengthBytes.HasValue)
                encodeOptions.InputLengthBytes = inputLengthBytes.Value;
            else if (inputLengthHunks.HasValue)
                encodeOptions.InputLengthBytes = inputLengthHunks.Value * hunkBytes;

            // Add ident metadata if provided
            if (identData != null)
            {
                encodeOptions.Metadata ??= new List<MetadataEntry>();
                ((List<MetadataEntry>)encodeOptions.Metadata).Add(
                    MetadataWriter.BuildIdentMetadata(identData)
                );
            }

            if (chsCylinders.HasValue && chsHeads.HasValue && chsSectors.HasValue)
            {
                ChdEncoder.CreateBlankWithChs(
                    outputPath,
                    chsCylinders.Value,
                    chsHeads.Value,
                    chsSectors.Value,
                    unitBytes,
                    hunkBytes,
                    codecTags,
                    encodeOptions
                );
            }
            else if (sizeBytes != null)
            {
                // chdman.cpp:2091-2131 — guess CHS from the size, then create with
                // totalsectors * sector_size (rounds small sizes UP to the CHS product).
                var geo = MetadataWriter.GuessChs(sizeBytes.Value, unitBytes);
                var chsBytes = (ulong)geo.Cylinders * geo.Heads * geo.Sectors * unitBytes;
                ChdEncoder.CreateBlank(
                    outputPath,
                    chsBytes,
                    hunkBytes,
                    unitBytes,
                    codecTags,
                    encodeOptions
                );
            }

            logger.LogSummary();
            log.Information("  Created {Size:N0} bytes", new FileInfo(outputPath).Length);
            VerifyResultChd(outputPath, outputParentPath);
            return true;
        }
        catch (Exception ex)
            when (ex is InvalidDataException or FileNotFoundException or ArgumentException)
        {
            log.UserError("--createhd failed: {Message}", ex.Message);
            return false;
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException)
        {
            log.Warning("--createhd failed: {Message}", ex.Message);
            return false;
        }
    }

    /// <summary>
    ///     Creates a CD CHD from a CUE sheet using the CHDSharp.Encoder, then verifies
    ///     the file with a deep CHDSharpLib check.
    /// </summary>
    /// <param name="inputPath">Path of the .cue file.</param>
    /// <param name="outputPath">Path of the output .chd file.</param>
    /// <param name="options">Optional <c>-c</c> codec list, <c>-hs</c> hunk size and <c>-us</c> unit size arguments.</param>
    private static bool CreateCdTest(string inputPath, string outputPath, string[] options)
    {
        var log = Log.Logger;
        if (!File.Exists(inputPath))
        {
            log.UserError("--createcd: input file not found: {Path}", inputPath);
            return false;
        }

        uint hunkSize = CdConstants.FramesPerHunk * CdConstants.FrameSize;
        uint unitBytes = CdConstants.FrameSize;
        string? codecs = null;
        string? parentPath = null;
        var verbose = false;
        var dvd = false;
        var force = false;
        int? taskCount = null;
        int? templateId = null;
        long? inputStartBytes = null;
        long? inputLengthBytes = null;
        long? inputStartHunk = null;
        long? inputLengthHunks = null;
        long? inputStartFrame = null;
        long? inputLengthFrames = null;
        if (
            !TryParseOptions(
                "createcd",
                options,
                ref hunkSize,
                ref unitBytes,
                ref codecs,
                ref parentPath,
                ref verbose,
                ref taskCount,
                ref dvd,
                ref templateId,
                ref inputStartBytes,
                ref inputLengthBytes,
                ref force,
                ref inputStartHunk,
                ref inputLengthHunks,
                ref inputStartFrame,
                ref inputLengthFrames
            )
        )
            return false;

        if (File.Exists(outputPath) && !force)
        {
            Console.Error.WriteLine($"Error: file already exists ({outputPath})");
            Console.Error.WriteLine("Use --force (or -f) to force overwriting");
            log.UserError(
                "Output file already exists: {Path} (use --force to overwrite)",
                outputPath
            );
            return false;
        }

        // chdman.cpp:2184 parse_hunk_size for createcd: required=2448 default=19584
        var hunkExplicitCd = options.Contains("--hunksize") || options.Contains("-hs") ||
                             options.Contains("--hunk-size");
        ChdHeaderInfo? parentHdrCd = null;
        if (
            parentPath != null
            && !TryReadParentHeader("createcd", parentPath, out parentHdrCd)
        )
            return false;

        if (parentHdrCd != null && parentHdrCd.UnitBytes != CdConstants.FrameSize)
        {
            Console.Error.WriteLine(
                $"Error: Output parent CHD sector size {parentHdrCd.UnitBytes} bytes does not match CD-ROM frame size {CdConstants.FrameSize} bytes");
            log.UserError(
                "Output parent CHD sector size {ParentUnit} bytes does not match CD-ROM frame size {FrameSize} bytes",
                parentHdrCd.UnitBytes, CdConstants.FrameSize);
            return false;
        }

        if (hunkExplicitCd && parentHdrCd != null && parentHdrCd.HunkBytes != hunkSize)
        {
            Console.Error.WriteLine(
                $"Error: Specified hunk size {hunkSize} bytes does not match output parent CHD hunk size {parentHdrCd.HunkBytes} bytes");
            log.UserError(
                "Specified hunk size {Hunk} bytes does not match output parent CHD hunk size {ParentHunk} bytes",
                hunkSize, parentHdrCd.HunkBytes);
            return false;
        }

        if (!hunkExplicitCd && parentHdrCd != null)
            hunkSize = parentHdrCd.HunkBytes;

        if (hunkSize < 16)
        {
            Console.Error.WriteLine("Error: Invalid hunk size (minimum 16)");
            log.UserError("Invalid hunk size {Hunk} (minimum 16)", hunkSize);
            return false;
        }

        if (hunkSize > 1024 * 1024)
        {
            Console.Error.WriteLine("Error: Invalid hunk size (maximum 1048576)");
            log.UserError("Invalid hunk size {Hunk} (maximum 1048576)", hunkSize);
            return false;
        }

        if (hunkSize % CdConstants.FrameSize != 0)
        {
            Console.Error.WriteLine(
                $"Error: Hunk size {hunkSize} bytes is not a whole multiple of {CdConstants.FrameSize}");
            log.UserError("Hunk size {Hunk} bytes is not a whole multiple of {Unit}", hunkSize, CdConstants.FrameSize);
            return false;
        }

        // Apply documented default codecs for CD when -c is omitted
        codecs ??= "cdlz,cdzl,cdfl";

        // -c auto: detect the platform and pick the smart codec preset (CHDlite parity).
        if (string.Equals(codecs, "auto", StringComparison.OrdinalIgnoreCase))
        {
            var detected = PlatformDetector.Detect(inputPath);
            var preset = PlatformDetector.AutoCodecs(detected.Platform, "cd");
            codecs = preset != null ? string.Join(",", preset.Select(CodecTags.ToString)) : "zlib";
            log.Information("  Detected {Platform}; using codecs {Codecs}", detected, codecs);
        }

        try
        {
            var codecTags = ChdCodecs.ParseCodecTags(codecs);
            log.Information(
                "Creating CD CHD: {Input} -> {Output}  (hunk {Hunk}B, unit {Unit}B, codecs {Codecs}{Parent}{Tasks})",
                Path.GetFileName(inputPath),
                outputPath,
                hunkSize,
                unitBytes,
                string.Join(",", codecTags.Select(CodecTags.ToString)),
                parentPath != null ? $", parent {Path.GetFileName(parentPath)}" : "",
                taskCount.HasValue ? $", {taskCount} tasks" : ""
            );
            var logger = new EncodeProgressLogger(verbose);
            var encodeOptions = logger.Options;

            if (taskCount.HasValue)
                encodeOptions.TaskCount = taskCount;

            if (parentPath != null)
                encodeOptions.ParentPath = parentPath;

            ChdEncoder.EncodeCd(
                inputPath,
                outputPath,
                hunkSize,
                unitBytes,
                codecTags,
                encodeOptions
            );
            logger.LogSummary();
            log.Information("  Created ({File:N0} bytes)", new FileInfo(outputPath).Length);
            VerifyResultChd(outputPath, parentPath);
        }
        // Malformed descriptors and unreadable source images (unrecognized ISO sector size,
        // malformed CUE/GDI/TOC, truncated BIN/WAV, missing referenced file) are user-input
        // errors: the same input fails the same way in chdman, so they must not be reported
        // as application defects.
        catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException or ArgumentException)
        {
            log.UserError("--createcd failed: {Message}", ex.Message);
            return false;
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException)
        {
            log.Warning("--createcd failed: {Message}", ex.Message);
            return false;
        }

        return true;
    }

    /// <summary>
    ///     Creates a laserdisc CHD from an AVI file using the CHDSharp.Encoder ('avhu' codec),
    ///     then verifies the result with a deep CHDSharpLib check.
    /// </summary>
    /// <param name="inputPath">Path of the source .avi file.</param>
    /// <param name="outputPath">Path of the output .chd file.</param>
    /// <param name="options">
    ///     Optional <c>-c</c> codec list, <c>-isf</c>/<c>-if</c> frame range,
    ///     <c>-np</c> task count, <c>-op</c> output parent, and <c>-v</c> verbose arguments.
    /// </param>
    private static bool CreateLdTest(string inputPath, string outputPath, string[] options)
    {
        var log = Log.Logger;
        if (!File.Exists(inputPath))
        {
            log.UserError("--createld: input file not found: {Path}", inputPath);
            return false;
        }

        uint hunkBytes = 0;
        string? codecs = null;
        string? outputParentPath = null;
        long startFrame = 0;
        long? lengthFrames = null;
        var verbose = false;
        var force = false;
        int? taskCount = null;
        var createldSeen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < options.Length; i++)
        {
            var arg = options[i];
            if (string.IsNullOrEmpty(arg) || arg[0] != '-')
            {
                log.UserError("Error: Expected option, not parameter");
                PrintCommandHelp("createld");
                return false;
            }

            string canonical;
            bool hasParam;
            switch (arg)
            {
                case "--compression" or "-c" or "--codecs":
                    canonical = "compression";
                    hasParam = true;
                    break;
                case "--hunksize" or "-hs":
                    canonical = "hunksize";
                    hasParam = true;
                    break;
                case "--inputstartframe" or "-isf":
                    canonical = "inputstartframe";
                    hasParam = true;
                    break;
                case "--inputframes" or "-if":
                    canonical = "inputframes";
                    hasParam = true;
                    break;
                case "--outputparent" or "-op":
                    canonical = "outputparent";
                    hasParam = true;
                    break;
                case "--numprocessors" or "-np" or "-t" or "--tasks":
                    canonical = "numprocessors";
                    hasParam = true;
                    break;
                case "--force" or "-f":
                    canonical = "force";
                    hasParam = false;
                    break;
                case "-v" or "--verbose":
                    canonical = "verbose";
                    hasParam = false;
                    break;
                default:
                    log.UserError("Error: Option '{Option}' not valid for this command", arg);
                    PrintCommandHelp("createld");
                    return false;
            }

            if (createldSeen.Contains(canonical))
            {
                log.UserError("Error: Multiple parameters of the same type specified");
                PrintCommandHelp("createld");
                return false;
            }

            if (hasParam)
            {
                if (i + 1 >= options.Length || (!string.IsNullOrEmpty(options[i + 1]) && options[i + 1][0] == '-'))
                {
                    log.UserError("Error: Option is missing parameter");
                    PrintCommandHelp("createld");
                    return false;
                }

                var param = options[++i];
                switch (canonical)
                {
                    case "compression": codecs = param; break;
                    case "hunksize":
                        if (!TryParseSizeWithSuffix(param, out uint hs) || hs == 0)
                        {
                            log.UserError("Invalid hunk size: {Value}", param);
                            return false;
                        }

                        hunkBytes = hs;
                        break;
                    case "inputstartframe":
                        if (!TryParseSizeWithSuffix(param, out long isf) || isf < 0)
                        {
                            log.UserError("Invalid input start frame: {Value}", param);
                            return false;
                        }

                        startFrame = isf;
                        break;
                    case "inputframes":
                        if (!TryParseSizeWithSuffix(param, out long ifr) || ifr < 1)
                        {
                            log.UserError("Invalid input frame count: {Value}", param);
                            return false;
                        }

                        lengthFrames = ifr;
                        break;
                    case "outputparent": outputParentPath = param.Replace("\"", ""); break;
                    case "numprocessors":
                        if (!int.TryParse(param, CultureInfo.InvariantCulture, out var t) || t < 1 || t > 64)
                        {
                            log.UserError("Invalid task count (1-64): {Value}", param);
                            return false;
                        }

                        taskCount = t;
                        break;
                }
            }
            else
            {
                switch (canonical)
                {
                    case "force": force = true; break;
                    case "verbose": verbose = true; break;
                }
            }

            createldSeen.Add(canonical);
        }

        if (File.Exists(outputPath) && !force)
        {
            Console.Error.WriteLine($"Error: file already exists ({outputPath})");
            Console.Error.WriteLine("Use --force (or -f) to force overwriting");
            log.UserError(
                "Output file already exists: {Path} (use --force to overwrite)",
                outputPath
            );
            return false;
        }

        try
        {
            var codecTags = ChdCodecs.ParseCodecTags(codecs ?? "avhu");
            var logger = new EncodeProgressLogger(verbose);
            var encodeOptions = logger.Options;

            if (taskCount.HasValue)
                encodeOptions.TaskCount = taskCount;

            if (outputParentPath != null)
                encodeOptions.ParentPath = outputParentPath;

            log.Information(
                "Creating laserdisc CHD: {Input} -> {Output}  (codecs {Codecs}{Parent}{Tasks})",
                Path.GetFileName(inputPath),
                outputPath,
                string.Join(",", codecTags.Select(CodecTags.ToString)),
                outputParentPath != null ? $", parent {Path.GetFileName(outputParentPath)}" : "",
                taskCount.HasValue ? $", {taskCount} tasks" : ""
            );

            var info = ChdEncoder.EncodeLaserDisc(
                inputPath,
                outputPath,
                hunkBytes,
                codecTags,
                encodeOptions,
                startFrame,
                lengthFrames
            );

            log.Information(
                "  Frame rate:   {Fps}.{FpsFrac:D6}",
                info.FpsTimes1Million / 1000000,
                info.FpsTimes1Million % 1000000
            );
            log.Information(
                "  Frame size:   {Width} x {Height}{Interlaced}",
                info.Width,
                info.Interlaced ? info.Height * 2 : info.Height,
                info.Interlaced ? " interlaced" : ""
            );
            log.Information(
                "  Audio:        {Channels} channels at {Rate} Hz",
                info.Channels,
                info.SampleRate
            );
            log.Information(
                "  Frames:       {Frames} ({First}..{Last})",
                info.Frames,
                info.FirstFrame,
                info.FirstFrame + info.Frames - 1
            );
            log.Information(
                "  Hunk size:    {Hunk} bytes ({Samples} max samples/frame)",
                info.HunkBytes,
                info.MaxSamplesPerFrame
            );
            log.Information("  Created ({File:N0} bytes)", new FileInfo(outputPath).Length);
            VerifyResultChd(outputPath, outputParentPath);
        }
        catch (Exception ex)
            when (ex
                      is ArgumentException
                      or NotSupportedException
                      or InvalidDataException
                      or IOException
                      or UnauthorizedAccessException
                 )
        {
            log.Warning("--createld failed: {Message}", ex.Message);
            return false;
        }

        return true;
    }

    /// <summary>
    ///     Extracts a laserdisc CHD back to an AVI file and verifies the result.
    /// </summary>
    private static bool ExtractLdTest(string inputPath, string outputPath, string[] options)
    {
        var log = Log.Logger;
        if (!File.Exists(inputPath))
        {
            log.UserError("extractld: input file not found: {Path}", inputPath);
            return false;
        }

        long startFrame = 0;
        long? lengthFrames = null;
        var force = false;
        string? parentPath = null;
        var extractLdSeen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < options.Length; i++)
        {
            var arg = options[i];
            if (string.IsNullOrEmpty(arg) || arg[0] != '-')
            {
                log.UserError("Error: Expected option, not parameter");
                PrintCommandHelp("extractld");
                return false;
            }

            string canonical;
            bool hasParam;
            switch (arg)
            {
                case "--inputstartframe" or "-isf":
                    canonical = "inputstartframe";
                    hasParam = true;
                    break;
                case "--inputframes" or "-if":
                    canonical = "inputframes";
                    hasParam = true;
                    break;
                case "--inputparent" or "-ip":
                    canonical = "inputparent";
                    hasParam = true;
                    break;
                case "--force" or "-f":
                    canonical = "force";
                    hasParam = false;
                    break;
                default:
                    log.UserError("Error: Option '{Option}' not valid for this command", arg);
                    PrintCommandHelp("extractld");
                    return false;
            }

            if (extractLdSeen.Contains(canonical))
            {
                log.UserError("Error: Multiple parameters of the same type specified");
                PrintCommandHelp("extractld");
                return false;
            }

            if (hasParam)
            {
                if (i + 1 >= options.Length || (!string.IsNullOrEmpty(options[i + 1]) && options[i + 1][0] == '-'))
                {
                    log.UserError("Error: Option is missing parameter");
                    PrintCommandHelp("extractld");
                    return false;
                }

                var param = options[++i];
                switch (canonical)
                {
                    case "inputstartframe":
                        if (!TryParseSizeWithSuffix(param, out long sf) || sf < 0)
                        {
                            log.UserError("Invalid input start frame: {Value}", param);
                            return false;
                        }

                        startFrame = sf;
                        break;
                    case "inputframes":
                        if (!TryParseSizeWithSuffix(param, out long ifr) || ifr <= 0)
                        {
                            log.UserError("Invalid input frames: {Value}", param);
                            return false;
                        }

                        lengthFrames = ifr;
                        break;
                    case "inputparent":
                        parentPath = param.Replace("\"", "");
                        break;
                }
            }
            else
            {
                force = true;
            }

            extractLdSeen.Add(canonical);
        }

        if (File.Exists(outputPath) && !force)
        {
            Console.Error.WriteLine($"Error: file already exists ({outputPath})");
            Console.Error.WriteLine("Use --force (or -f) to force overwriting");
            log.UserError(
                "Output file already exists: {Path} (use --force to overwrite)",
                outputPath
            );
            return false;
        }

        try
        {
            log.Information(
                "Extracting laserdisc CHD: {Input} -> {Output}",
                Path.GetFileName(inputPath),
                outputPath
            );
            ChdEncoder.ExtractLaserDisc(
                inputPath,
                outputPath,
                parentPath,
                startFrame,
                lengthFrames
            );
            log.Information(
                "  Created {File} ({Size:N0} bytes)",
                Path.GetFileName(outputPath),
                new FileInfo(outputPath).Length
            );
        }
        catch (Exception ex)
            when (ex
                      is ArgumentException
                      or NotSupportedException
                      or InvalidDataException
                      or IOException
                      or UnauthorizedAccessException
                 )
        {
            log.Warning("--extractld failed: {Message}", ex.Message);
            return false;
        }

        return true;
    }

    /// <summary>
    ///     Prints the built-in hard disk geometry templates (MAME's <c>listtemplates</c>).
    /// </summary>
    private static void ListTemplates()
    {
        Log.Logger.Information("");
        Log.Logger.Information(
            "ID  Manufacturer  Model           Cylinders  Heads  Sectors  Sector Size  Total Size"
        );
        Log.Logger.Information(
            "------------------------------------------------------------------------------------"
        );
        for (var id = 0; id < HardDiskTemplates.Templates.Length; id++)
        {
            var t = HardDiskTemplates.Templates[id];
            Log.Logger.Information(
                "{Id,2}  {Manufacturer,-13} {Model,-15} {Cylinders,9}  {Heads,5}  {Sectors,7}  {SectorSize,11}  {TotalMb,7} MB",
                id,
                t.Manufacturer,
                t.Model,
                t.Cylinders,
                t.Heads,
                t.Sectors,
                t.SectorSize,
                t.TotalMb
            );
        }
    }

    /// <summary>
    ///     Parses optional codec/hunk/unit/parent/task/template/verbose arguments from the CLI.
    ///     Matches chdman strictness: unknown option → error, duplicate → error, missing param → error,
    ///     per-command valid-option check, and isb/ish/isf &amp; ib/ih/if mutual exclusion (chdman.cpp:1216).
    ///     Accepts both chdman-style (<c>--hunksize</c>, <c>--numprocessors</c>) and legacy-style (<c>--hunk-size</c>,
    ///     <c>--tasks</c>) names.
    /// </summary>
    private static bool TryParseOptions(
        string command,
        string[] options,
        ref uint hunkSize,
        ref uint unitSize,
        ref string? codecs,
        ref string? parentPath,
        ref bool verbose,
        ref int? taskCount,
        ref bool dvd,
        ref int? templateId,
        ref long? inputStartBytes,
        ref long? inputLengthBytes,
        ref bool force,
        ref long? inputStartHunk,
        ref long? inputLengthHunks,
        ref long? inputStartFrame,
        ref long? inputLengthFrames
    )
    {
        var optionDefs = new Dictionary<string, (string canonical, bool hasParam)>(StringComparer.Ordinal)
        {
            ["--compression"] = ("compression", true),
            ["-c"] = ("compression", true),
            ["--inputparent"] = ("inputparent", true),
            ["-ip"] = ("inputparent", true),
            ["--outputparent"] = ("outputparent", true),
            ["-op"] = ("outputparent", true),
            ["--hunksize"] = ("hunksize", true),
            ["-hs"] = ("hunksize", true),
            ["--hunk-size"] = ("hunksize", true),
            ["--unitsize"] = ("unitsize", true),
            ["-us"] = ("unitsize", true),
            ["--unit-size"] = ("unitsize", true),
            ["--numprocessors"] = ("numprocessors", true),
            ["-np"] = ("numprocessors", true),
            ["--tasks"] = ("numprocessors", true),
            ["-t"] = ("numprocessors", true),
            ["--template"] = ("template", true),
            ["-tp"] = ("template", true),
            ["--inputstartbyte"] = ("inputstartbyte", true),
            ["-isb"] = ("inputstartbyte", true),
            ["--inputstarthunk"] = ("inputstarthunk", true),
            ["-ish"] = ("inputstarthunk", true),
            ["--inputstartframe"] = ("inputstartframe", true),
            ["-isf"] = ("inputstartframe", true),
            ["--inputbytes"] = ("inputbytes", true),
            ["-ib"] = ("inputbytes", true),
            ["--inputhunks"] = ("inputhunks", true),
            ["-ih"] = ("inputhunks", true),
            ["--inputframes"] = ("inputframes", true),
            ["-if"] = ("inputframes", true),
            ["--dvd"] = ("dvd", false),
            ["-d"] = ("dvd", false),
            ["--force"] = ("force", false),
            ["-f"] = ("force", false),
            ["--verbose"] = ("verbose", false),
            ["-v"] = ("verbose", false)
        };

        HashSet<string> valid;
        switch (command)
        {
            case "createraw":
                valid = new HashSet<string>(StringComparer.Ordinal)
                {
                    "compression", "hunksize", "unitsize", "inputstartbyte", "inputstarthunk", "inputbytes",
                    "inputhunks", "outputparent", "numprocessors", "force", "verbose", "dvd"
                };
                break;
            case "createcd":
                valid = new HashSet<string>(StringComparer.Ordinal)
                {
                    "compression", "hunksize", "outputparent", "numprocessors", "force", "verbose"
                };
                break;
            case "createdvd":
                valid = new HashSet<string>(StringComparer.Ordinal)
                {
                    "compression", "hunksize", "inputstartbyte", "inputstarthunk", "inputbytes", "inputhunks",
                    "outputparent", "numprocessors", "force", "verbose"
                };
                break;
            case "createld":
                valid = new HashSet<string>(StringComparer.Ordinal)
                {
                    "compression", "hunksize", "inputstartframe", "inputframes", "outputparent", "numprocessors",
                    "force", "verbose"
                };
                break;
            default:
                valid = new HashSet<string>(StringComparer.Ordinal)
                {
                    "compression", "hunksize", "unitsize", "inputstartbyte", "inputstarthunk", "inputstartframe",
                    "inputbytes", "inputhunks", "inputframes", "outputparent", "inputparent", "numprocessors", "force",
                    "verbose", "dvd", "template"
                };
                break;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < options.Length; i++)
        {
            var arg = options[i];
            if (string.IsNullOrEmpty(arg) || arg[0] != '-')
            {
                Log.Logger.UserError("Error: Expected option, not parameter");
                PrintCommandHelp(command);
                return false;
            }

            if (!optionDefs.TryGetValue(arg, out var def))
            {
                Log.Logger.UserError("Error: Option '{Option}' not valid for this command", arg);
                PrintCommandHelp(command);
                return false;
            }

            var canonical = def.canonical;
            if (!valid.Contains(canonical))
            {
                Log.Logger.UserError("Error: Option '{Option}' not valid for this command", arg);
                PrintCommandHelp(command);
                return false;
            }

            if (seen.Contains(canonical))
            {
                Log.Logger.UserError("Error: Multiple parameters of the same type specified");
                PrintCommandHelp(command);
                return false;
            }

            if (def.hasParam)
            {
                if (i + 1 >= options.Length || (!string.IsNullOrEmpty(options[i + 1]) && options[i + 1][0] == '-'))
                {
                    Log.Logger.UserError("Error: Option is missing parameter");
                    PrintCommandHelp(command);
                    return false;
                }

                var param = options[++i];
                switch (canonical)
                {
                    case "compression":
                        codecs = param;
                        break;
                    case "inputparent":
                    case "outputparent":
                        parentPath = param.Replace("\"", "");
                        break;
                    case "hunksize":
                        if (!TryParseSizeWithSuffix(param, out uint hs) || hs == 0)
                        {
                            Log.Logger.UserError("Invalid hunk size: {Value}", param);
                            return false;
                        }

                        hunkSize = hs;
                        break;
                    case "unitsize":
                        if (!TryParseSizeWithSuffix(param, out uint us) || us == 0)
                        {
                            Log.Logger.UserError("Invalid unit size: {Value}", param);
                            return false;
                        }

                        unitSize = us;
                        break;
                    case "numprocessors":
                        if (!int.TryParse(param, CultureInfo.InvariantCulture, out var t) || t < 1 || t > 64)
                        {
                            Log.Logger.UserError("Invalid task count (1-64): {Value}", param);
                            return false;
                        }

                        taskCount = t;
                        break;
                    case "template":
                        if (!int.TryParse(param, CultureInfo.InvariantCulture, out var tp) || tp < 0 ||
                            tp >= HardDiskTemplates.Templates.Length)
                        {
                            Log.Logger.UserError("Invalid template ID (0-{Max}): {Value}",
                                HardDiskTemplates.Templates.Length - 1, param);
                            return false;
                        }

                        templateId = tp;
                        break;
                    case "inputstartbyte":
                        if (!TryParseSizeWithSuffix(param, out long isb) || isb < 0)
                        {
                            Log.Logger.UserError("Invalid input start byte: {Value}", param);
                            return false;
                        }

                        inputStartBytes = isb;
                        break;
                    case "inputstarthunk":
                        if (!TryParseSizeWithSuffix(param, out long ish) || ish < 0)
                        {
                            Log.Logger.UserError("Invalid input start hunk: {Value}", param);
                            return false;
                        }

                        inputStartHunk = ish;
                        break;
                    case "inputstartframe":
                        if (!TryParseSizeWithSuffix(param, out long isf) || isf < 0)
                        {
                            Log.Logger.UserError("Invalid input start frame: {Value}", param);
                            return false;
                        }

                        inputStartFrame = isf;
                        break;
                    case "inputbytes":
                        if (!TryParseSizeWithSuffix(param, out long ib) || ib <= 0)
                        {
                            Log.Logger.UserError("Invalid input bytes: {Value}", param);
                            return false;
                        }

                        inputLengthBytes = ib;
                        break;
                    case "inputhunks":
                        if (!TryParseSizeWithSuffix(param, out long ih) || ih <= 0)
                        {
                            Log.Logger.UserError("Invalid input hunks: {Value}", param);
                            return false;
                        }

                        inputLengthHunks = ih;
                        break;
                    case "inputframes":
                        if (!TryParseSizeWithSuffix(param, out long ifr) || ifr <= 0)
                        {
                            Log.Logger.UserError("Invalid input frames: {Value}", param);
                            return false;
                        }

                        inputLengthFrames = ifr;
                        break;
                    default:
                        Log.Logger.UserError("Error: Option '{Option}' not valid for this command", arg);
                        PrintCommandHelp(command);
                        return false;
                }

                seen.Add(canonical);
            }
            else
            {
                switch (canonical)
                {
                    case "dvd":
                        dvd = true;
                        break;
                    case "force":
                        force = true;
                        break;
                    case "verbose":
                        verbose = true;
                        break;
                    default:
                        Log.Logger.UserError("Error: Option '{Option}' not valid for this command", arg);
                        PrintCommandHelp(command);
                        return false;
                }

                seen.Add(canonical);
            }
        }

        if (inputStartBytes.HasValue && inputStartHunk.HasValue)
        {
            Log.Logger.UserError("Error: Start offset cannot be specified in both bytes and hunks");
            PrintCommandHelp(command);
            return false;
        }

        if (inputStartBytes.HasValue && inputStartFrame.HasValue)
        {
            Log.Logger.UserError("Error: Start offset cannot be specified in both bytes and frames");
            PrintCommandHelp(command);
            return false;
        }

        if (inputStartHunk.HasValue && inputStartFrame.HasValue)
        {
            Log.Logger.UserError("Error: Start offset cannot be specified in both hunks and frames");
            PrintCommandHelp(command);
            return false;
        }

        if (inputLengthBytes.HasValue && inputLengthHunks.HasValue)
        {
            Log.Logger.UserError("Error: Length cannot be specified in both bytes and hunks");
            PrintCommandHelp(command);
            return false;
        }

        if (inputLengthBytes.HasValue && inputLengthFrames.HasValue)
        {
            Log.Logger.UserError("Error: Length cannot be specified in both bytes and frames");
            PrintCommandHelp(command);
            return false;
        }

        if (inputLengthHunks.HasValue && inputLengthFrames.HasValue)
        {
            Log.Logger.UserError("Error: Length cannot be specified in both hunks and frames");
            PrintCommandHelp(command);
            return false;
        }

        return true;
    }

    /// <summary>
    ///     Legacy overload for callers that don't pass a command name — defaults to createraw validation.
    /// </summary>
    private static bool TryParseOptions(
        string[] options,
        ref uint hunkSize,
        ref uint unitSize,
        ref string? codecs,
        ref string? parentPath,
        ref bool verbose,
        ref int? taskCount,
        ref bool dvd,
        ref int? templateId,
        ref long? inputStartBytes,
        ref long? inputLengthBytes,
        ref bool force,
        ref long? inputStartHunk,
        ref long? inputLengthHunks,
        ref long? inputStartFrame,
        ref long? inputLengthFrames
    )
    {
        return TryParseOptions(
            "createraw",
            options,
            ref hunkSize,
            ref unitSize,
            ref codecs,
            ref parentPath,
            ref verbose,
            ref taskCount,
            ref dvd,
            ref templateId,
            ref inputStartBytes,
            ref inputLengthBytes,
            ref force,
            ref inputStartHunk,
            ref inputLengthHunks,
            ref inputStartFrame,
            ref inputLengthFrames
        );
    }

    /// <summary>
    ///     Re-compresses a CHD file into a new CHD with the target codecs (<c>--copy</c>),
    ///     cloning the source's metadata, then verifies the result with a deep CHDSharpLib check.
    /// </summary>
    /// <param name="inputPath">Path of the source CHD file.</param>
    /// <param name="outputPath">Path of the output .chd file.</param>
    /// <param name="options">
    ///     Optional <c>-c</c> codec list, <c>-np</c> task count, <c>-ip</c> source
    ///     parent, <c>-op</c> output parent, <c>-hs</c> hunk size, <c>-isb</c>/<c>-ish</c> input start,
    ///     <c>-ib</c>/<c>-ih</c> input length, <c>--no-upgrade</c> to preserve legacy metadata, and
    ///     <c>-v</c> verbose arguments.
    /// </param>
    private static bool CopyTest(string inputPath, string outputPath, string[] options)
    {
        var log = Log.Logger;
        if (!File.Exists(inputPath))
        {
            log.UserError("--copy: input file not found: {Path}", inputPath);
            return false;
        }

        string? codecs = null;
        string? sourceParentPath = null;
        string? outputParentPath = null;
        var verbose = false;
        var force = false;
        int? taskCount = null;
        var noUpgrade = false;
        uint? hunkSize = null;
        long? inputStartBytes = null;
        long? inputLengthBytes = null;
        long? inputStartHunk = null;
        long? inputLengthHunks = null;
        var copySeen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < options.Length; i++)
        {
            var arg = options[i];
            if (string.IsNullOrEmpty(arg) || arg[0] != '-')
            {
                log.UserError("Error: Expected option, not parameter");
                PrintCommandHelp("copy");
                return false;
            }

            string canonical;
            bool hasParam;
            switch (arg)
            {
                case "--compression" or "-c" or "--codecs":
                    canonical = "compression";
                    hasParam = true;
                    break;
                case "-ip" or "--inputparent":
                    canonical = "inputparent";
                    hasParam = true;
                    break;
                case "-op" or "--outputparent":
                    canonical = "outputparent";
                    hasParam = true;
                    break;
                case "--numprocessors" or "-np" or "-t" or "--tasks":
                    canonical = "numprocessors";
                    hasParam = true;
                    break;
                case "--hunksize" or "-hs":
                    canonical = "hunksize";
                    hasParam = true;
                    break;
                case "--inputstartbyte" or "-isb":
                    canonical = "inputstartbyte";
                    hasParam = true;
                    break;
                case "--inputstarthunk" or "-ish":
                    canonical = "inputstarthunk";
                    hasParam = true;
                    break;
                case "--inputbytes" or "-ib":
                    canonical = "inputbytes";
                    hasParam = true;
                    break;
                case "--inputhunks" or "-ih":
                    canonical = "inputhunks";
                    hasParam = true;
                    break;
                case "--no-upgrade":
                    canonical = "no-upgrade";
                    hasParam = false;
                    break;
                case "--force" or "-f":
                    canonical = "force";
                    hasParam = false;
                    break;
                case "-v" or "--verbose":
                    canonical = "verbose";
                    hasParam = false;
                    break;
                default:
                    log.UserError("Error: Option '{Option}' not valid for this command", arg);
                    PrintCommandHelp("copy");
                    return false;
            }

            if (copySeen.Contains(canonical))
            {
                log.UserError("Error: Multiple parameters of the same type specified");
                PrintCommandHelp("copy");
                return false;
            }

            if (hasParam)
            {
                if (i + 1 >= options.Length || (!string.IsNullOrEmpty(options[i + 1]) && options[i + 1][0] == '-'))
                {
                    log.UserError("Error: Option is missing parameter");
                    PrintCommandHelp("copy");
                    return false;
                }

                var param = options[++i];
                switch (canonical)
                {
                    case "compression": codecs = param; break;
                    case "inputparent": sourceParentPath = param.Replace("\"", ""); break;
                    case "outputparent": outputParentPath = param.Replace("\"", ""); break;
                    case "numprocessors":
                        if (!int.TryParse(param, CultureInfo.InvariantCulture, out var t) || t < 1 || t > 64)
                        {
                            log.UserError("Invalid task count (1-64): {Value}", param);
                            return false;
                        }

                        taskCount = t;
                        break;
                    case "hunksize":
                        if (!TryParseSizeWithSuffix(param, out uint hs) || hs == 0)
                        {
                            log.UserError("Invalid hunk size: {Value}", param);
                            return false;
                        }

                        hunkSize = hs;
                        break;
                    case "inputstartbyte":
                        if (!TryParseSizeWithSuffix(param, out long isb) || isb < 0)
                        {
                            log.UserError("Invalid input start byte: {Value}", param);
                            return false;
                        }

                        inputStartBytes = isb;
                        break;
                    case "inputstarthunk":
                        if (!TryParseSizeWithSuffix(param, out long ish) || ish < 0)
                        {
                            log.UserError("Invalid input start hunk: {Value}", param);
                            return false;
                        }

                        inputStartHunk = ish;
                        break;
                    case "inputbytes":
                        if (!TryParseSizeWithSuffix(param, out long ib) || ib <= 0)
                        {
                            log.UserError("Invalid input bytes: {Value}", param);
                            return false;
                        }

                        inputLengthBytes = ib;
                        break;
                    case "inputhunks":
                        if (!TryParseSizeWithSuffix(param, out long ih) || ih <= 0)
                        {
                            log.UserError("Invalid input hunks: {Value}", param);
                            return false;
                        }

                        inputLengthHunks = ih;
                        break;
                }
            }
            else
            {
                switch (canonical)
                {
                    case "no-upgrade": noUpgrade = true; break;
                    case "force": force = true; break;
                    case "verbose": verbose = true; break;
                }
            }

            copySeen.Add(canonical);
        }

        if (inputStartBytes.HasValue && inputStartHunk.HasValue)
        {
            log.UserError("Error: Start offset cannot be specified in both bytes and hunks");
            PrintCommandHelp("copy");
            return false;
        }

        if (inputLengthBytes.HasValue && inputLengthHunks.HasValue)
        {
            log.UserError("Error: Length cannot be specified in both bytes and hunks");
            PrintCommandHelp("copy");
            return false;
        }

        if (File.Exists(outputPath) && !force)
        {
            Console.Error.WriteLine($"Error: file already exists ({outputPath})");
            Console.Error.WriteLine("Use --force (or -f) to force overwriting");
            log.UserError(
                "Output file already exists: {Path} (use --force to overwrite)",
                outputPath
            );
            return false;
        }

        try
        {
            // chdman.cpp:2426 get_compression_defaults — when -c omitted, pick per-type defaults
            IReadOnlyList<uint>? codecTags;
            if (codecs != null)
            {
                codecTags = ChdCodecs.ParseCodecTags(codecs);
            }
            else
            {
                IReadOnlyList<uint>? defaults = null;
                try
                {
                    var tmpErr = ChdFile.Open(inputPath, sourceParentPath, out var tmpChd);
                    if (tmpErr == ChdError.Chderrnone && tmpChd != null)
                        using (tmpChd)
                        {
                            if (tmpChd.IsHdd || tmpChd.IsDvd)
                                defaults = [CodecTags.Lzma, CodecTags.Zlib, CodecTags.Huff, CodecTags.Flac];
                            else if (tmpChd.Metadata.Any(m => string.Equals(m.Tag, "AVAV", StringComparison.Ordinal)))
                                defaults = [CodecTags.Avhu];
                            else if (tmpChd.IsCd || tmpChd.IsGdRom)
                                defaults = [CodecTags.Cdlz, CodecTags.Cdzl, CodecTags.Cdfl];
                            else
                                defaults = [CodecTags.Lzma, CodecTags.Zlib, CodecTags.Huff, CodecTags.Flac];
                        }
                }
                catch (Exception ex)
                {
                    Log.Logger.Debug(ex, "Could not determine default codecs for {Path}; using encoder default",
                        inputPath);
                }

                codecTags = defaults;
            }

            // For display, resolve null (open failed) to the encoder's fallback string
            var displayTags = codecTags ?? [CodecTags.Zlib];
            log.Information(
                "Copying CHD: {Input} -> {Output}  (codecs {Codecs}{SourceParent}{OutputParent}{Tasks}{Upgrade})",
                Path.GetFileName(inputPath),
                outputPath,
                string.Join(",", displayTags.Select(CodecTags.ToString)),
                sourceParentPath != null
                    ? $", source parent {Path.GetFileName(sourceParentPath)}"
                    : "",
                outputParentPath != null
                    ? $", output parent {Path.GetFileName(outputParentPath)}"
                    : "",
                taskCount.HasValue ? $", {taskCount} tasks" : "",
                noUpgrade ? ", no metadata upgrade" : ""
            );

            // chdman copy: -ish/-ih are in units of the *input* CHD's hunk size (parse_input_start_end:1203)
            uint sourceHunkBytes = 4096;
            uint sourceUnitBytesForCopy = 0;
            try
            {
                var herr = Chd.ReadHeader(inputPath, out var shdr);
                if (herr == ChdError.Chderrnone && shdr != null && shdr.HunkBytes != 0)
                {
                    sourceHunkBytes = shdr.HunkBytes;
                    sourceUnitBytesForCopy = shdr.UnitBytes;
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "Could not read source header for {Path}; using defaults", inputPath);
            }

            // chdman.cpp:2474-2477 parse_hunk_size + factor check for copy (also validates parent inheritance)
            {
                ChdHeaderInfo? outParentHdr = null;
                if (
                    outputParentPath != null
                    && !TryReadParentHeader("copy", outputParentPath, out outParentHdr)
                )
                    return false;

                uint effectiveHunk;
                if (hunkSize.HasValue)
                {
                    effectiveHunk = hunkSize.Value;
                    if (outParentHdr != null && outParentHdr.HunkBytes != effectiveHunk)
                    {
                        Console.Error.WriteLine(
                            $"Error: Specified hunk size {effectiveHunk} bytes does not match output parent CHD hunk size {outParentHdr.HunkBytes} bytes");
                        log.UserError(
                            "Specified hunk size {Hunk} bytes does not match output parent CHD hunk size {ParentHunk} bytes",
                            effectiveHunk, outParentHdr.HunkBytes);
                        return false;
                    }
                }
                else if (outParentHdr != null)
                {
                    effectiveHunk = outParentHdr.HunkBytes;
                }
                else
                {
                    effectiveHunk = sourceHunkBytes;
                }

                if (effectiveHunk < 16)
                {
                    Console.Error.WriteLine("Error: Invalid hunk size (minimum 16)");
                    log.UserError("Invalid hunk size {Hunk} (minimum 16)", effectiveHunk);
                    return false;
                }

                if (effectiveHunk > 1024 * 1024)
                {
                    Console.Error.WriteLine("Error: Invalid hunk size (maximum 1048576)");
                    log.UserError("Invalid hunk size {Hunk} (maximum 1048576)", effectiveHunk);
                    return false;
                }

                if (sourceUnitBytesForCopy != 0 && effectiveHunk % sourceUnitBytesForCopy != 0)
                {
                    Console.Error.WriteLine(
                        $"Error: Hunk size {effectiveHunk} bytes is not a whole multiple of {sourceUnitBytesForCopy}");
                    log.UserError("Hunk size {Hunk} bytes is not a whole multiple of {Unit}", effectiveHunk,
                        sourceUnitBytesForCopy);
                    return false;
                }

                if (outParentHdr != null && sourceUnitBytesForCopy != 0 &&
                    outParentHdr.UnitBytes != sourceUnitBytesForCopy)
                {
                    Console.Error.WriteLine(
                        $"Error: Output parent CHD unit size {outParentHdr.UnitBytes} bytes does not match source unit size {sourceUnitBytesForCopy} bytes");
                    log.UserError(
                        "Output parent CHD unit size {ParentUnit} bytes does not match source unit size {Unit} bytes",
                        outParentHdr.UnitBytes, sourceUnitBytesForCopy);
                    return false;
                }

                if (effectiveHunk % sourceHunkBytes != 0 && sourceHunkBytes % effectiveHunk != 0)
                {
                    Console.Error.WriteLine("Error: Hunk size is not a whole multiple or factor of input hunk size");
                    log.UserError("Hunk size is not a whole multiple or factor of input hunk size");
                    return false;
                }
            }

            var encodeOptions = new ChdEncodeOptions
            {
                SourceParentPath = sourceParentPath,
                ParentPath = outputParentPath,
                TaskCount = taskCount,
                NoMetadataUpgrade = noUpgrade,
                HunkBytes = hunkSize
            };

            if (inputStartBytes.HasValue)
                encodeOptions.InputStartBytes = inputStartBytes.Value;
            else if (inputStartHunk.HasValue)
                encodeOptions.InputStartBytes = inputStartHunk.Value * sourceHunkBytes;

            if (inputLengthBytes.HasValue)
                encodeOptions.InputLengthBytes = inputLengthBytes.Value;
            else if (inputLengthHunks.HasValue)
                encodeOptions.InputLengthBytes = inputLengthHunks.Value * sourceHunkBytes;

            var logger = new EncodeProgressLogger(verbose);
            encodeOptions.HunkCompleted = logger.Options.HunkCompleted;

            ChdEncoder.Copy(inputPath, outputPath, codecTags, encodeOptions);
            logger.LogSummary();
            log.Information("  Created {Size:N0} bytes", new FileInfo(outputPath).Length);
            VerifyResultChd(outputPath, outputParentPath);
            return true;
        }
        catch (Exception ex)
            when (ex
                      is ArgumentException
                      or IOException
                      or InvalidDataException
                      or UnauthorizedAccessException
                      or FileNotFoundException
                 )
        {
            log.Warning("--copy failed: {Message}", ex.Message);
            return false;
        }
    }

    /// <summary>
    ///     Runs a deep CHDSharpLib check on a created CHD file (raw + combined SHA1);
    ///     for differential children the parent CHD is supplied so parent references resolve.
    /// </summary>
    private static void VerifyResultChd(string path, string? parentPath = null)
    {
        if (parentPath != null)
        {
            var parentResult = Chd.CheckFileWithParent(path, parentPath);
            if (parentResult.IsSuccess)
                Log.Logger.Information(
                    "  Verified OK (V{Version}, sha1={Sha1}, parent={Parent})",
                    parentResult.Version,
                    parentResult.Sha1Hex,
                    Path.GetFileName(parentPath)
                );
            else
                Log.Logger.Warning("  Verified FAILED: {Error}", parentResult.Error);

            return;
        }

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var result = Chd.CheckFile(fs, Path.GetFileName(path), true);
        if (result.IsSuccess)
            Log.Logger.Information(
                "  Verified OK (V{Version}, sha1={Sha1})",
                result.Version,
                result.Sha1Hex
            );
        else
            Log.Logger.Warning("  Verified FAILED: {Error}", result.Error);
    }

    /// <summary>
    ///     Detects the game platform of a disc image (CHD or raw/descriptor file) and prints
    ///     the platform, title, and manufacturer ID.
    /// </summary>
    private static void DetectTest(string file)
    {
        var log = Log.Logger;
        if (!File.Exists(file))
        {
            log.UserError("--detect: file not found: {Path}", file);
            return;
        }

        try
        {
            DiscPlatformInfo result;
            if (file.EndsWith(".chd", StringComparison.OrdinalIgnoreCase))
                result = DiscDetector.DetectChd(file);
            else
                result = PlatformDetector.Detect(file);

            log.Information("{File}: {Platform}", Path.GetFileName(file), result.ToString());
            if (result.Platform != DiscPlatform.Unknown)
            {
                var preset = PlatformDetector.AutoCodecs(
                    result.Platform,
                    result.Platform == DiscPlatform.Dvd ? "dvd" : "cd"
                );
                if (preset != null)
                    log.Information(
                        "  Recommended codecs: {Codecs}",
                        string.Join(",", preset.Select(CodecTags.ToString))
                    );
            }
        }
        catch (Exception ex)
            when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            log.Warning("--detect failed: {Message}", ex.Message);
        }
    }

    /// <summary>Verifies a CHD, optionally repairing mismatched SHA-1 header fields (<c>--fix</c>).</summary>
    private static bool VerifyTest(string[] args)
    {
        var log = Log.Logger;
        var file = ParseInput(args, 0);
        if (string.IsNullOrWhiteSpace(file))
        {
            Console.Error.WriteLine("Error: Required parameters missing");
            log.UserError("verify requires a .chd file path");
            PrintCommandHelp("verify");
            return false;
        }
        // chdman.cpp:3508 strict validation for verify: valid {input, inputparent, fix}
        {
            var verifyDefs = new Dictionary<string, (string canonical, bool hasParam)>(StringComparer.Ordinal)
            {
                ["--input"] = ("input", true), ["-i"] = ("input", true),
                ["--inputparent"] = ("inputparent", true), ["-ip"] = ("inputparent", true),
                ["--fix"] = ("fix", false), ["-f"] = ("fix", false)
            };
            var verifyValid = new HashSet<string>(StringComparer.Ordinal) { "input", "inputparent", "fix" };
            var seenVerify = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                if (string.IsNullOrEmpty(arg) || arg[0] != '-')
                    continue; // positional file path; ignore here
                if (!verifyDefs.TryGetValue(arg, out var def))
                {
                    Console.Error.WriteLine($"Error: Option '{arg}' not valid for this command");
                    log.UserError("Error: Option '{Option}' not valid for this command", arg);
                    PrintCommandHelp("verify");
                    return false;
                }

                if (!verifyValid.Contains(def.canonical))
                {
                    Console.Error.WriteLine($"Error: Option '{arg}' not valid for this command");
                    log.UserError("Error: Option '{Option}' not valid for this command", arg);
                    PrintCommandHelp("verify");
                    return false;
                }

                if (seenVerify.Contains(def.canonical))
                {
                    Console.Error.WriteLine("Error: Multiple parameters of the same type specified");
                    log.UserError("Error: Multiple parameters of the same type specified");
                    PrintCommandHelp("verify");
                    return false;
                }

                if (def.hasParam)
                {
                    if (i + 1 >= args.Length || (!string.IsNullOrEmpty(args[i + 1]) && args[i + 1][0] == '-'))
                    {
                        Console.Error.WriteLine("Error: Option is missing parameter");
                        log.UserError("Error: Option is missing parameter");
                        PrintCommandHelp("verify");
                        return false;
                    }

                    i++; // skip param
                }

                seenVerify.Add(def.canonical);
            }
        }

        var fix =
            args.Contains("--fix", StringComparer.Ordinal)
            || args.Contains("-f", StringComparer.Ordinal);
        if (fix)
        {
            var err = Chd.CheckFileAndRepair(file, out var repaired);
            if (!err.IsSuccess)
            {
                log.Warning("Verify failed: {Error}", err);
                return false;
            }

            if (repaired)
                log.Information("  Fixed mismatched SHA-1 field(s); re-verifying...");
        }

        string? parentFile = null;
        for (var i = 0; i < args.Length - 1; i++)
            if (args[i] is "-ip" or "--inputparent")
            {
                parentFile = args[i + 1];
                break;
            }

        var result =
            parentFile != null
                ? Chd.CheckFileWithParent(file, parentFile)
                : Chd.CheckFileWithParent(file, (string?)null);
        if (result.IsSuccess)
        {
            log.Information(
                "  Verified OK (V{Version}, sha1={Sha1})",
                result.Version,
                result.Sha1Hex
            );
            return true;
        }

        log.Warning("  Verified FAILED: {Error}", result.Error);
        return false;
    }

    /// <summary>
    ///     Prints a full header/map dump (chdman <c>info</c> + CHDlite header-dump parity):
    ///     version, sizes, codecs per map slot, map CRC-16 status, parent linkage, and metadata list.
    /// </summary>
    private static bool InfoTest(string[] args)
    {
        var log = Log.Logger;
        var file = ParseInput(args, 0);
        if (string.IsNullOrWhiteSpace(file))
        {
            Console.Error.WriteLine("Error: Required parameters missing");
            log.UserError("info requires a .chd file path");
            PrintCommandHelp("info");
            return false;
        }

        var verbose = false;
        {
            var infoDefs = new Dictionary<string, (string canonical, bool hasParam)>(StringComparer.Ordinal)
            {
                ["--input"] = ("input", true), ["-i"] = ("input", true),
                ["--verbose"] = ("verbose", false), ["-v"] = ("verbose", false)
            };
            var infoValid = new HashSet<string>(StringComparer.Ordinal) { "input", "verbose" };
            var seenInfo = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                if (!arg.StartsWith('-'))
                    continue; // positional file path; ignore here
                if (!infoDefs.TryGetValue(arg, out var def))
                {
                    Console.Error.WriteLine($"Error: Option '{arg}' not valid for this command");
                    log.UserError("Error: Option '{Option}' not valid for this command", arg);
                    PrintCommandHelp("info");
                    return false;
                }

                if (!infoValid.Contains(def.canonical))
                {
                    Console.Error.WriteLine($"Error: Option '{arg}' not valid for this command");
                    log.UserError("Error: Option '{Option}' not valid for this command", arg);
                    PrintCommandHelp("info");
                    return false;
                }

                if (seenInfo.Contains(def.canonical))
                {
                    Console.Error.WriteLine("Error: Multiple parameters of the same type specified");
                    log.UserError("Error: Multiple parameters of the same type specified");
                    PrintCommandHelp("info");
                    return false;
                }

                if (def.hasParam)
                {
                    if (i + 1 >= args.Length || (!string.IsNullOrEmpty(args[i + 1]) && args[i + 1][0] == '-'))
                    {
                        Console.Error.WriteLine("Error: Option is missing parameter");
                        log.UserError("Error: Option is missing parameter");
                        PrintCommandHelp("info");
                        return false;
                    }

                    i++;
                }

                seenInfo.Add(def.canonical);
                if (string.Equals(def.canonical, "verbose", StringComparison.OrdinalIgnoreCase))
                    verbose = true;
            }
        }

        var err = Chd.ReadHeader(file, out var header);
        if (err != ChdError.Chderrnone || header == null)
        {
            log.Warning("Info failed: {Error}", err);
            return false;
        }

        // Match chdman info output format exactly (Key: Value)
        Console.WriteLine($"Input file:   {Path.GetFileName(file)}");
        Console.WriteLine($"File Version: {header.Version}");

        var compression = header.Compression;
        Console.WriteLine($"Logical size: {BigintString(header.TotalBytes)} bytes");
        Console.WriteLine($"Hunk Size:    {BigintString(header.HunkBytes)} bytes");
        Console.WriteLine($"Total Hunks:  {BigintString(header.TotalHunks)}");
        Console.WriteLine($"Unit Size:    {BigintString(header.UnitBytes)} bytes");
        Console.WriteLine($"Total Units:  {BigintString(header.UnitCount)}");
        Console.WriteLine($"Compression:  {CompressionString(compression)}");

        // CHD file size
        long chdSize = 0;
        try
        {
            chdSize = new FileInfo(file).Length;
        }
        catch (Exception ex)
        {
            Log.Logger.Debug(ex, "Could not get file size for {Path}", file);
        }

        Console.WriteLine($"CHD size:     {BigintString((ulong)chdSize)} bytes");
        if (compression.Length > 0 && compression[0] != ChdCodec.None && header.TotalBytes != 0)
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"Ratio:        {100.0 * chdSize / header.TotalBytes:F1}%"));

        // SHA-1 hashes
        var overall = header.Sha1;
        if (overall != null && !Util.IsAllZeroArray(overall))
        {
            Console.WriteLine($"SHA1:         {Util.ToHex(overall)}");
            if (header.Version >= 4)
                Console.WriteLine($"Data SHA1:    {Util.ToHex(header.RawSha1)}");
        }

        var parent = header.ParentSha1;
        if (parent != null && !Util.IsAllZeroArray(parent))
            Console.WriteLine($"Parent SHA1:  {Util.ToHex(parent)}");

        // Metadata listing
        if (header.MetaOffset == 0 && !verbose)
            return true;

        var openErr = ChdFile.Open(file, out var chd);
        if (openErr != ChdError.Chderrnone || chd == null)
        {
            if (header.MetaOffset != 0)
                log.Warning("  Cannot open for metadata listing: {Error}", openErr);
            return true;
        }

        using (chd)
        {
            if (header.MetaOffset != 0)
            {
                // chdman prints each metadata entry with its per-tag index (0, 1, 2...)
                var tagIndices = new Dictionary<string, uint>(StringComparer.Ordinal);
                foreach (var meta in chd.Metadata)
                {
                    var index = tagIndices.GetValueOrDefault(meta.Tag);
                    tagIndices[meta.Tag] = index + 1;

                    var tagDisplay = IsPrintableTag(meta.Tag)
                        ? $"'{meta.Tag}'"
                        : $"0x{TagValue(meta.Tag):X8}";
                    Console.WriteLine(
                        $"Metadata:     Tag={tagDisplay}  Index={index}  Length={meta.Data.Length} bytes"
                    );

                    // Print data preview (up to 60 chars, or full if verbose)
                    var count = verbose ? meta.Data.Length : Math.Min(60, meta.Data.Length);
                    var preview = new StringBuilder();
                    for (var ci = 0; ci < count; ci++)
                    {
                        var b = meta.Data[ci];
                        preview.Append(b is >= 32 and < 127 ? (char)b : '.');
                    }

                    Console.WriteLine($"              {preview}");
                }
            }

            if (verbose)
            {
                // chdman.cpp:1721 — per-codec hunk stats via hunk_info, not decompression
                var hunkCount = chd.HunkCount;
                var counts = new Dictionary<string, int>(StringComparer.Ordinal);
                for (uint h = 0; h < hunkCount; h++)
                {
                    string name;
                    try
                    {
                        name = chd.GetHunkCodecName(h);
                    }
                    catch (Exception ex)
                    {
                        Log.Logger.Debug(ex, "GetHunkCodecName failed for hunk {Hunk}", h);
                        name = "error";
                    }

                    counts[name] = counts.GetValueOrDefault(name) + 1;
                }

                // Preserve chdman order: Uncompressed, Copy from self, Copy from parent,
                // Legacy mini, then codec slots in header order, then Unknown/error.
                var order = new List<string>
                {
                    "Uncompressed",
                    "Copy from self",
                    "Copy from parent",
                    "Legacy 8-byte mini",
                    "Unallocated"
                };
                foreach (var c in chd.Compression)
                {
                    if (c == ChdCodec.None)
                        continue;
                    var n = ChdFile.GetHunkCodecNameForCodec(c);
                    if (!order.Contains(n, StringComparer.Ordinal))
                        order.Add(n);
                }

                // Secondary codec (V3/V4) may be distinct
                if (chd.SecondaryCodec != ChdCodec.None && chd.SecondaryCodec != ChdCodec.Error)
                {
                    var sn = ChdFile.GetHunkCodecNameForCodec(chd.SecondaryCodec);
                    if (!order.Contains(sn, StringComparer.Ordinal))
                        order.Add(sn);
                }

                // Add any remaining names (Unknown, error, etc.) sorted
                foreach (var k in counts.Keys.OrderBy(k => k, StringComparer.Ordinal))
                    if (!order.Contains(k, StringComparer.Ordinal))
                        order.Add(k);

                Console.WriteLine();
                Console.WriteLine("     Hunks  Percent  Name");
                Console.WriteLine("----------  -------  ------------------------------------");
                foreach (var name in order)
                {
                    if (!counts.TryGetValue(name, out var cnt) || cnt == 0)
                        continue;
                    var pct = 100.0 * cnt / hunkCount;
                    Console.WriteLine($"{BigintString((ulong)cnt),10}   {pct,5:F1}%  {name,-40}");
                }

                // Any leftover not in order (should be none)
                foreach (var kv in counts.OrderByDescending(k => k.Value))
                {
                    if (order.Contains(kv.Key, StringComparer.Ordinal))
                        continue;
                    var pct = 100.0 * kv.Value / hunkCount;
                    Console.WriteLine($"{BigintString((ulong)kv.Value),10}   {pct,5:F1}%  {kv.Key,-40}");
                }
            }
        }

        return true;
    }

    /// <summary>chdman.cpp:2054 — reads IDNT metadata from parent CHD if present (no error if missing).</summary>
    private static bool TryGetParentIdent(string? parentPath, out byte[]? identData)
    {
        identData = null;
        if (string.IsNullOrEmpty(parentPath) || !File.Exists(parentPath))
            return false;
        try
        {
            var err = ChdFile.Open(parentPath, out var chd);
            if (err != ChdError.Chderrnone || chd == null)
                return false;
            using (chd)
            {
                var gErr = chd.GetMetadata("IDNT", 0, out var entry);
                if (gErr != ChdError.Chderrnone || entry == null)
                    return false;
                identData = entry.Data.ToArray();
                return true;
            }
        }
        catch (Exception ex)
        {
            Log.Logger.Debug(ex, "Unable to read parent ident metadata from {Path}", parentPath);
            return false;
        }
    }

    /// <summary>chdman.cpp:2076-2083 — reads GDDD hard-disk metadata from parent CHD and parses CYLS:….</summary>
    private static bool TryGetParentGddd(string? parentPath, out uint cyl, out uint heads, out uint secs, out uint bps,
        out string error)
    {
        cyl = heads = secs = bps = 0;
        error = "";
        if (string.IsNullOrEmpty(parentPath) || !File.Exists(parentPath))
        {
            error = "Unable to find hard disk metadata in parent CHD";
            return false;
        }

        try
        {
            var err = ChdFile.Open(parentPath, out var chd);
            if (err != ChdError.Chderrnone || chd == null)
            {
                error = "Unable to find hard disk metadata in parent CHD";
                return false;
            }

            using (chd)
            {
                var gErr = chd.GetMetadata("GDDD", 0, out var entry);
                if (gErr != ChdError.Chderrnone || entry == null)
                {
                    error = "Unable to find hard disk metadata in parent CHD";
                    return false;
                }

                var text = entry.GetText().Trim();
                // chdman HARD_DISK_METADATA_FORMAT = "CYLS:%d,HEADS:%d,SECS:%d,BPS:%d"
                // Parse with sscanf parity: must have 4 values
                var cylIdx = text.IndexOf("CYLS:", StringComparison.Ordinal);
                var headsIdx = text.IndexOf("HEADS:", StringComparison.Ordinal);
                var secsIdx = text.IndexOf("SECS:", StringComparison.Ordinal);
                var bpsIdx = text.IndexOf("BPS:", StringComparison.Ordinal);
                if (cylIdx < 0 || headsIdx < 0 || secsIdx < 0 || bpsIdx < 0)
                {
                    error = "Error parsing hard disk metadata in parent CHD";
                    return false;
                }

                try
                {
                    // Extract numbers between labels: CYLS:xxx,HEADS:yyy,SECS:zzz,BPS:www
                    var cylStr = text.Substring(cylIdx + 5, headsIdx - (cylIdx + 5)).Trim().TrimEnd(',');
                    var headsStr = text.Substring(headsIdx + 6, secsIdx - (headsIdx + 6)).Trim().TrimEnd(',');
                    var secsStr = text.Substring(secsIdx + 5, bpsIdx - (secsIdx + 5)).Trim().TrimEnd(',');
                    var bpsStr = text.Substring(bpsIdx + 4).Trim();
                    if (!uint.TryParse(cylStr, out cyl) || !uint.TryParse(headsStr, out heads) ||
                        !uint.TryParse(secsStr, out secs) || !uint.TryParse(bpsStr, out bps))
                    {
                        error = "Error parsing hard disk metadata in parent CHD";
                        return false;
                    }

                    return true;
                }
                catch (Exception ex)
                {
                    Log.Logger.Debug(ex, "Error parsing hard disk metadata in parent CHD {Path}", parentPath);
                    error = "Error parsing hard disk metadata in parent CHD";
                    return false;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Logger.Debug(ex, "Unable to find hard disk metadata in parent CHD {Path}", parentPath);
            error = "Unable to find hard disk metadata in parent CHD";
            return false;
        }
    }

    /// <summary>Formats a number with comma thousands separators (chdman parity: "65,536", not "065,536").</summary>
    private static string BigintString(ulong value)
    {
        if (value == 0)
            return "0";

        var chunks = new List<string>();
        while (value != 0)
        {
            chunks.Add((value % 1000).ToString());
            value /= 1000;
        }

        // most-significant chunk first, no leading zeros; later chunks are zero-padded to 3
        var sb = new StringBuilder(chunks[^1]);
        for (var i = chunks.Count - 2; i >= 0; i--)
        {
            sb.Append(',');
            var chunk = chunks[i];
            for (var pad = chunk.Length; pad < 3; pad++)
                sb.Append('0');
            sb.Append(chunk);
        }

        return sb.ToString();
    }

    /// <summary>Formats codec tags like chdman: "zlib (Deflate), lzma (LZMA)" or "none".</summary>
    private static string CompressionString(IReadOnlyList<ChdCodec> codecs)
    {
        var active = codecs.Where(c => c != ChdCodec.None).ToArray();
        if (active.Length == 0)
            return "none";

        return string.Join(
            ", ",
            active.Select(c =>
            {
                var name = CodecTagName(c);
                var desc = CodecDescription(c);
                return $"{name} ({desc})";
            })
        );
    }

    private static string CodecDescription(ChdCodec codec)
    {
        return codec switch
        {
            ChdCodec.Zlib => "Deflate",
            ChdCodec.Lzma => "LZMA",
            ChdCodec.Zstd => "Zstandard",
            ChdCodec.Huffman => "Huffman",
            ChdCodec.Flac => "FLAC",
            ChdCodec.Cdzlib => "CD Deflate",
            ChdCodec.Cdlzma => "CD LZMA",
            ChdCodec.Cdzstd => "CD Zstandard",
            ChdCodec.Cdflac => "CD FLAC",
            _ => CodecTagName(codec)
        };
    }

    private static string CodecTagName(ChdCodec codec)
    {
        Span<char> chars = stackalloc char[4];
        var value = (uint)codec;
        chars[0] = (char)((value >> 24) & 0xFF);
        chars[1] = (char)((value >> 16) & 0xFF);
        chars[2] = (char)((value >> 8) & 0xFF);
        chars[3] = (char)(value & 0xFF);
        return new string(chars);
    }

    private static uint TagValue(string tag)
    {
        var bytes = Encoding.ASCII.GetBytes(tag);
        if (bytes.Length != 4)
            return 0;

        return ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
    }

    private static bool IsPrintableTag(string tag)
    {
        return tag.All(c => c >= 32 && c < 127);
    }

    /// <summary>
    ///     Dumps a metadata entry (chdman <c>dumpmeta</c> parity): prints text entries to the
    ///     console, writes the raw payload to <c>-o</c> when given.
    /// </summary>
    private static void DumpMetaTest(string[] args)
    {
        var log = Log.Logger;
        string? file = null;
        string? tag = null;
        uint index = 0;
        string? outFile = null;
        var force = false;
        for (var i = 0; i < args.Length; i++)
            switch (args[i])
            {
                case "--input" or "-i" when i + 1 < args.Length:
                    file = args[++i].Replace("\"", "");
                    break;
                case "--tag" or "-t" when i + 1 < args.Length:
                    tag = args[++i];
                    break;
                case "--index" or "-ix" when i + 1 < args.Length:
                    if (!uint.TryParse(args[++i], out index))
                    {
                        log.UserError("Invalid metadata index: {Value}", args[i]);
                        return;
                    }

                    break;
                case "--output" or "-o" when i + 1 < args.Length:
                    outFile = args[++i];
                    break;
                case "--force" or "-f":
                    force = true;
                    break;
                default:
                    if (file == null && !args[i].StartsWith('-'))
                    {
                        file = args[i].Replace("\"", "");
                        break;
                    }

                    log.UserError("Unknown option: {Option}", args[i]);
                    return;
            }

        if (file == null)
        {
            log.UserError("dumpmeta requires --input <file>");
            return;
        }

        if (tag is not { Length: 4 })
        {
            log.UserError("dumpmeta requires a 4-character tag (--tag)");
            return;
        }

        var err = ChdFile.Open(file, out var chd);
        if (err != ChdError.Chderrnone || chd == null)
        {
            log.UserError("dumpmeta: open failed: {Error}", err);
            return;
        }

        using (chd)
        {
            err = chd.GetMetadata(tag, index, out var entry);
            if (err != ChdError.Chderrnone || entry == null)
            {
                log.UserError("dumpmeta: metadata not found ({Error})", err);
                return;
            }

            if (outFile == null)
            {
                using var stdout = Console.OpenStandardOutput();
                stdout.Write(entry.Data, 0, entry.Data.Length);
                stdout.Flush();
                return;
            }

            if (File.Exists(outFile) && !force)
            {
                log.UserError(
                    "Output file already exists: {Path} (use --force to overwrite)",
                    outFile
                );
                return;
            }

            try
            {
                File.WriteAllBytes(outFile, entry.Data);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                log.UserError("dumpmeta: cannot write output file {Path}: {Message}", outFile, ex.Message);
                return;
            }

            log.Information(
                "{Tag} flags=0x{Flags:X2} length={Length}",
                entry.Tag,
                entry.Flags,
                entry.Data.Length
            );
            log.Information("  Wrote {Length} bytes to {Path}", entry.Data.Length, outFile);
        }
    }

    /// <summary>
    ///     Computes hashes over a CHD's content (CHDlite <c>hash_content</c> parity) with
    ///     text/JSON/SFV output, optionally per-track for CD images.
    /// </summary>
    private static bool HashTest(string[] args)
    {
        var log = Log.Logger;
        string? file = null;
        var hashes = ChdHashType.Sha1;
        var format = "text";
        var perTrack = false;
        for (var i = 0; i < args.Length; i++)
            switch (args[i])
            {
                case "--input" or "-i" when i + 1 < args.Length:
                    file = args[++i].Replace("\"", "");
                    break;
                case "--hashes" when i + 1 < args.Length:
                {
                    var types = ChdHashType.None;
                    foreach (
                        var name in args[++i]
                            .Split(
                                ',',
                                StringSplitOptions.RemoveEmptyEntries
                                | StringSplitOptions.TrimEntries
                            )
                    )
                        switch (name.ToLowerInvariant())
                        {
                            case "sha1":
                                types |= ChdHashType.Sha1;
                                break;
                            case "sha256":
                                types |= ChdHashType.Sha256;
                                break;
                            case "crc32":
                                types |= ChdHashType.Crc32;
                                break;
                            case "xxh3":
                                types |= ChdHashType.Xxh3;
                                break;
                            default:
                                log.UserError(
                                    "Unknown hash type: {Name} (valid: sha1, sha256, crc32, xxh3)",
                                    name
                                );
                                return false;
                        }

                    if (types == ChdHashType.None)
                    {
                        log.UserError("--hashes must specify at least one hash type");
                        return false;
                    }

                    hashes = types;
                    break;
                }
                case "--result" when i + 1 < args.Length:
                    format = args[++i].ToLowerInvariant();
                    if (format is not ("text" or "json" or "sfv"))
                    {
                        log.UserError("Invalid result format [{Format}] (text|json|sfv)", format);
                        return false;
                    }

                    break;
                case "--tracks":
                    perTrack = true;
                    break;
                default:
                    if (file == null && !args[i].StartsWith('-'))
                    {
                        file = args[i].Replace("\"", "");
                        break;
                    }

                    log.UserError("Unknown option: {Option}", args[i]);
                    return false;
            }

        if (file == null)
        {
            log.UserError("hash requires --input <file>");
            return false;
        }

        if (
            string.Equals(format, "sfv", StringComparison.Ordinal)
            && (hashes & ChdHashType.Crc32) == ChdHashType.None
        )
        {
            log.UserError("sfv output requires crc32; use --hashes crc32");
            return false;
        }

        IReadOnlyList<ChdHashResult> results;
        try
        {
            results = Chd.ComputeHashes(file, hashes, perTrack: perTrack);
        }
        catch (Exception ex)
            when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            log.UserError("hash failed: {Message}", ex.Message);
            return false;
        }

        switch (format)
        {
            case "json":
            {
                var jsonArray = new JsonArray();
                foreach (var r in results)
                {
                    var obj = new JsonObject
                    {
                        ["track"] = r.TrackNumber,
                        ["offset"] = r.StartOffset,
                        ["length"] = r.Length
                    };
                    if (r.Sha1 != null)
                        obj["sha1"] = r.ToHex(ChdHashType.Sha1);

                    if (r.Sha256 != null)
                        obj["sha256"] = r.ToHex(ChdHashType.Sha256);

                    if (r.Crc32 != null)
                        obj["crc32"] = r.ToHex(ChdHashType.Crc32);

                    if (r.Xxh3 != null)
                        obj["xxh3"] = r.ToHex(ChdHashType.Xxh3);

                    jsonArray.Add(obj);
                }

                log.Information("{Json}", jsonArray.ToJsonString());
                break;
            }
            case "sfv":
                foreach (var r in results)
                {
                    var name = r.TrackNumber is { } tn
                        ? $"track{tn:D2}.bin"
                        : Path.GetFileName(file);
                    if (r.Crc32 is { } crc)
                        log.Information("{Name} {Crc:X8}", name, crc);
                }

                break;
            default:
                foreach (var r in results)
                {
                    var prefix = r.TrackNumber is { } trackNum
                        ? $"track {trackNum:D2}"
                        : "whole file";
                    log.Information("{Prefix}:", prefix);
                    if (r.Sha1 != null)
                        log.Information("  SHA-1:   {Hash}", r.ToHex(ChdHashType.Sha1));
                    if (r.Sha256 != null)
                        log.Information("  SHA-256: {Hash}", r.ToHex(ChdHashType.Sha256));
                    if (r.Crc32 != null)
                        log.Information("  CRC-32:  {Hash}", r.ToHex(ChdHashType.Crc32));
                    if (r.Xxh3 != null)
                        log.Information("  XXH3:    {Hash}", r.ToHex(ChdHashType.Xxh3));
                }

                break;
        }

        return true;
    }

    /// <summary>
    ///     Batch mode (CHDlite <c>cmd_auto_batch</c> parity): scans a directory for
    ///     .chd/.cue/.gdi/.iso inputs and extracts or creates CHDs with a bounded worker pool.
    /// </summary>
    private static void BatchTest(string inputDir, string outputDir, string[] options)
    {
        var log = Log.Logger;
        var action = "extract";
        string? codecs = null;
        int? taskCount = null;
        for (var i = 0; i < options.Length; i++)
            switch (options[i])
            {
                case "--action" when i + 1 < options.Length:
                    action = options[++i].ToLowerInvariant();
                    if (action is not ("extract" or "create"))
                    {
                        log.UserError("Invalid action [{Action}] (extract|create)", action);
                        return;
                    }

                    break;
                case "--compression" or "-c" or "--codecs" when i + 1 < options.Length:
                    codecs = options[++i];
                    break;
                case "--numprocessors" or "-np" or "--tasks" or "-t"
                    when i + 1 < options.Length:
                    if (
                        !int.TryParse(
                            options[++i],
                            NumberStyles.Integer,
                            CultureInfo.InvariantCulture,
                            out var parsedTasks
                        )
                        || parsedTasks is < 1 or > 64
                    )
                    {
                        log.UserError("Invalid task count (1-64): {Value}", options[i]);
                        return;
                    }

                    taskCount = parsedTasks;
                    break;
                default:
                    log.UserError("Unknown option: {Option}", options[i]);
                    return;
            }

        if (!Directory.Exists(inputDir))
        {
            log.UserError("Input directory not found: {Path}", inputDir);
            return;
        }

        var files = new List<string>();
        try
        {
            Directory.CreateDirectory(outputDir);

            if (string.Equals(action, "extract", StringComparison.Ordinal))
                // Extract mode: only .chd files can be extracted
                files.AddRange(Directory.GetFiles(inputDir, "*.chd", SearchOption.TopDirectoryOnly));
            else
                // Create mode: .cue/.gdi/.iso are source formats; .chd files should not be re-encoded
                foreach (var pattern in new[] { "*.cue", "*.gdi", "*.iso" })
                    files.AddRange(
                        Directory.GetFiles(inputDir, pattern, SearchOption.TopDirectoryOnly)
                    );
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            log.UserError("Batch directory error: {Message}", ex.Message);
            return;
        }

        if (files.Count == 0)
        {
            log.UserError(
                "No {Files} found in {Path}",
                string.Equals(action, "extract", StringComparison.Ordinal)
                    ? ".chd files"
                    : ".cue/.gdi/.iso files",
                inputDir
            );
            return;
        }

        // concurrent = clamp(cores/4, 1..4), like CHDlite's auto-batch, unless overridden.
        var workers = taskCount ?? Math.Clamp(Environment.ProcessorCount / 4, 1, 4);
        var queue = new ConcurrentQueue<string>(files);
        var failures = new ConcurrentQueue<string>();
        var processed = 0;
        log.Information(
            "Batch {Action}: {Count} files, {Workers} workers",
            action,
            files.Count,
            workers
        );

        Parallel.For(
            0,
            workers,
            _ =>
            {
                while (queue.TryDequeue(out var input))
                    try
                    {
                        var baseName = Path.GetFileNameWithoutExtension(input);
                        if (string.Equals(action, "extract", StringComparison.Ordinal))
                        {
                            var err = ChdFile.Open(input, out var chd);
                            if (err != ChdError.Chderrnone || chd == null)
                                throw new InvalidDataException($"open failed: {err}");

                            using (chd)
                            {
                                chd.ExtractToDirectory(outputDir, baseName);
                            }
                        }
                        else
                        {
                            var codecTags = ChdCodecs.ParseCodecTags(codecs);
                            var encodeOptions = new ChdEncodeOptions();
                            if (taskCount.HasValue)
                                encodeOptions.TaskCount = taskCount.Value;

                            if (
                                input.EndsWith(".cue", StringComparison.OrdinalIgnoreCase)
                                || input.EndsWith(".gdi", StringComparison.OrdinalIgnoreCase)
                                || input.EndsWith(".iso", StringComparison.OrdinalIgnoreCase)
                            )
                            {
                                var outChd = Path.Combine(outputDir, baseName + ".chd");
                                ChdEncoder.EncodeCd(input, outChd, codecTags: codecTags, options: encodeOptions);
                            }
                            else
                            {
                                var outChd = Path.Combine(outputDir, baseName + ".chd");
                                ChdEncoder.EncodeRaw(input, outChd, codecTags: codecTags, options: encodeOptions);
                            }
                        }

                        Interlocked.Increment(ref processed);
                        log.Information(
                            "[{Done}/{Total}] {Action}: {Name}",
                            processed,
                            files.Count,
                            action,
                            Path.GetFileName(input)
                        );
                    }
                    catch (Exception ex)
                        when (ex
                                  is InvalidDataException
                                  or IOException
                                  or ArgumentException
                                  or UnauthorizedAccessException
                             )
                    {
                        failures.Enqueue($"{Path.GetFileName(input)}: {ex.Message}");
                        log.Warning(
                            "  FAIL: {Name}: {Message}",
                            Path.GetFileName(input),
                            ex.Message
                        );
                    }
            }
        );

        log.Information(
            "Batch complete: {Done} processed, {Failures} failed",
            processed,
            failures.Count
        );
        foreach (var f in failures)
            log.Information("  FAIL: {Failure}", f);
    }

    /// <summary>Adds or replaces a metadata entry (chdman <c>addmeta</c> parity).</summary>
    private static void AddMetaTest(string[] args)
    {
        var log = Log.Logger;
        string? file = null;
        string? tag = null;
        string? text = null;
        string? inputFile = null;
        uint index = 0;
        var noChecksum = false;
        for (var i = 0; i < args.Length; i++)
            switch (args[i])
            {
                case "--input" or "-i" when i + 1 < args.Length:
                    file = args[++i].Replace("\"", "");
                    break;
                case "--tag" or "-t" when i + 1 < args.Length:
                    tag = args[++i];
                    break;
                case "--valuetext" or "-vt" when i + 1 < args.Length:
                    text = args[++i];
                    break;
                case "--valuefile" or "-vf" when i + 1 < args.Length:
                    inputFile = args[++i];
                    break;
                case "--index" or "-ix" when i + 1 < args.Length:
                    if (!uint.TryParse(args[++i], out index))
                    {
                        log.UserError("Invalid metadata index: {Value}", args[i]);
                        return;
                    }

                    break;
                case "--nochecksum" or "-nocs":
                    noChecksum = true;
                    break;
                default:
                    if (file == null && !args[i].StartsWith('-'))
                    {
                        file = args[i].Replace("\"", "");
                        break;
                    }

                    log.UserError("Unknown option: {Option}", args[i]);
                    return;
            }

        if (file == null)
        {
            log.UserError("addmeta requires --input <file>");
            return;
        }

        if (tag is not { Length: 4 })
        {
            log.UserError("addmeta requires a 4-character tag (--tag)");
            return;
        }

        if (text != null && inputFile != null)
        {
            log.UserError("addmeta: specify either --valuetext or --valuefile, not both");
            return;
        }

        if (text == null && inputFile == null)
        {
            log.UserError("addmeta: specify either --valuetext or --valuefile");
            return;
        }

        byte[] data;
        if (inputFile != null)
        {
            try
            {
                data = File.ReadAllBytes(inputFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                log.UserError("Cannot read metadata file {Path}: {Message}", inputFile, ex.Message);
                return;
            }
        }
        else
        {
            text ??= "";
            if (text.Any(c => c > 127))
            {
                log.UserError(
                    "addmeta: --valuetext contains non-ASCII characters; use --valuefile with a binary file instead"
                );
                return;
            }

            // chdman addmeta --valuetext writes text.size()+1 bytes with NUL (chd.h:351)
            data = Encoding.ASCII.GetBytes(text + "\0");
        }

        var err = ChdFile.Open(file, out var chd);
        if (err != ChdError.Chderrnone || chd == null)
        {
            log.UserError("addmeta: open failed: {Error}", err);
            return;
        }

        using (chd)
        {
            var flags = noChecksum ? (byte)0 : ChdFile.MetadataChecksumFlag;
            err = chd.SetMetadata(tag, data, index, flags);
            if (err != ChdError.Chderrnone)
            {
                log.UserError("addmeta failed: {Error}", err);
                return;
            }

            log.Information(
                "  Added/replaced {Tag} (index {Index}, {Length} bytes)",
                tag,
                index,
                data.Length
            );
        }
    }

    /// <summary>Deletes a metadata entry (chdman <c>delmeta</c> parity).</summary>
    private static void DeleteMetaTest(string[] args)
    {
        var log = Log.Logger;
        string? file = null;
        string? tag = null;
        uint index = 0;
        for (var i = 0; i < args.Length; i++)
            switch (args[i])
            {
                case "--input" or "-i" when i + 1 < args.Length:
                    file = args[++i].Replace("\"", "");
                    break;
                case "--tag" or "-t" when i + 1 < args.Length:
                    tag = args[++i];
                    break;
                case "--index" or "-ix" when i + 1 < args.Length:
                    if (!uint.TryParse(args[++i], out index))
                    {
                        log.UserError("Invalid metadata index: {Value}", args[i]);
                        return;
                    }

                    break;
                default:
                    if (file == null && !args[i].StartsWith('-'))
                    {
                        file = args[i].Replace("\"", "");
                        break;
                    }

                    log.UserError("Unknown option: {Option}", args[i]);
                    return;
            }

        if (file == null)
        {
            log.UserError("delmeta requires --input <file>");
            return;
        }

        if (tag is not { Length: 4 })
        {
            log.UserError("delmeta requires a 4-character tag (--tag)");
            return;
        }

        var err = ChdFile.Open(file, out var chd);
        if (err != ChdError.Chderrnone || chd == null)
        {
            log.UserError("delmeta: open failed: {Error}", err);
            return;
        }

        using (chd)
        {
            err = chd.DeleteMetadata(tag, index);
            if (err != ChdError.Chderrnone)
            {
                log.UserError("delmeta failed: {Error}", err);
                return;
            }

            log.Information("  Deleted {Tag} (index {Index})", tag, index);
        }
    }

    /// <summary>
    ///     Parses a number string with an optional K/M/G suffix (e.g. "10M" = 10485760).
    ///     Matches MAME chdman's <c>parse_number()</c> behaviour.
    /// </summary>
    private static bool TryParseSizeWithSuffix(string s, out uint result)
    {
        if (TryParseSizeWithSuffix(s, out long r) && r is >= 0 and <= uint.MaxValue)
        {
            result = (uint)r;
            return true;
        }

        result = 0;
        return false;
    }

    /// <summary>
    ///     Parses a number string with an optional K/M/G suffix (e.g. "10M" = 10485760).
    ///     Matches MAME chdman's <c>parse_number()</c> (chdman.cpp:1087): scan digits, then
    ///     apply k/m/g multiplier, ignoring any trailing characters (so "10MB" = 10*MiB).
    /// </summary>
    private static bool TryParseSizeWithSuffix(string s, out long result)
    {
        result = 0;
        if (string.IsNullOrEmpty(s))
            return false;

        s = s.Trim();
        // scan forward over digits (chdman: while(isdigit(*string)))
        var idx = 0;
        while (idx < s.Length && char.IsDigit(s[idx]))
            idx++;

        if (idx == 0)
            return false; // no leading digits

        if (!long.TryParse(s.AsSpan(0, idx), CultureInfo.InvariantCulture, out var num) || num < 0)
            return false;

        long multiplier = 1;
        if (idx < s.Length)
        {
            var suffix = s[idx];
            switch (suffix)
            {
                case 'k' or 'K':
                    multiplier = 1024;
                    break;
                case 'm' or 'M':
                    multiplier = 1024 * 1024;
                    break;
                case 'g' or 'G':
                    multiplier = 1024L * 1024 * 1024;
                    break;
                default:
                    multiplier = 1;
                    break; // no multiplier, trailing chars ignored
            }
        }

        try
        {
            result = checked(num * multiplier);
        }
        catch (OverflowException ex)
        {
            Log.Logger.Debug(ex, "Size value {Value} overflows after applying the K/M/G suffix", s);
            return false;
        }

        return true;
    }

    /// <summary>
    ///     Parses a plain decimal number without K/M/G suffix, matching chdman's <c>sscanf I64FMT</c>
    ///     for <c>--size</c> (chdman.cpp:2035). Reads leading digits and silently ignores any
    ///     trailing characters (so "512K" parses as 512 bytes, exactly like chdman).
    /// </summary>
    private static bool TryParseScanSize(string s, out ulong result)
    {
        result = 0;
        if (string.IsNullOrWhiteSpace(s))
            return false;
        s = s.Trim();
        var idx = 0;
        while (idx < s.Length && char.IsDigit(s[idx]))
            idx++;
        if (idx == 0)
            return false;
        return ulong.TryParse(s.AsSpan(0, idx), NumberStyles.None, CultureInfo.InvariantCulture, out result);
    }

    /// <summary>
    ///     Formats a track number using chdman's printf-style <c>"%" + formatPart + "d"</c>
    ///     (chdman.cpp:2774 <c>util::string_format("%" + format_part + "d", tracknum+1)</c>).
    ///     Handles sign (+/-), zero-pad, width and left-align exactly as printf.
    /// </summary>
    private static string FormatTrackNumberWithPrintf(string formatPart, int trackNumber)
    {
        if (string.IsNullOrEmpty(formatPart))
            return trackNumber.ToString(CultureInfo.InvariantCulture);
        var plus = false;
        var minus = false;
        var rest = formatPart;
        if (rest.Length > 0 && rest[0] == '+')
        {
            plus = true;
            rest = rest.Substring(1);
        }
        else if (rest.Length > 0 && rest[0] == '-')
        {
            minus = true;
            rest = rest.Substring(1);
        }

        var zeroPad = rest.Length > 0 && rest[0] == '0';
        if (!int.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out var width) || width < 0)
            width = 0;
        var raw = trackNumber.ToString(CultureInfo.InvariantCulture);
        if (plus) raw = "+" + raw;
        if (width <= 0 || raw.Length >= width)
            return raw;
        if (minus)
            return raw.PadRight(width, ' ');
        if (zeroPad)
        {
            if (plus)
            {
                // sign + zero-pad digits to width: e.g. +03 width3 track1 => +01
                var digits = trackNumber.ToString(CultureInfo.InvariantCulture);
                var paddedDigits = digits.PadLeft(width - 1, '0');
                return "+" + paddedDigits;
            }

            return raw.PadLeft(width, '0');
        }

        return raw.PadLeft(width, ' ');
    }

    /// <summary>
    ///     Expands a chdman output bin template per chdman.cpp:2748-2793.
    ///     Mirrors leading_escape even/odd check, unknown-format warning, and
    ///     full_match replace-all semantics. No <c>%%</c> collapsing — chdman leaves
    ///     <c>%%</c> as-is (e.g. <c>%%%t</c> → <c>%%1</c> for track 1).
    /// </summary>
    private static string ExpandChdmanOutputBinTemplate(
        string template,
        int trackNumber,
        bool isSplitBin)
    {
        var formatted = template;
        // Iterate over matches in original template sequentially (regex_search loop)
        foreach (Match m in ChdmanVariablesRegex.Matches(template))
        {
            var leading = m.Groups["lead"].Value;
            var full = m.Groups["spec"].Value;
            var part = m.Groups["part"].Value;
            var type = m.Groups["type"].Value;
            if (leading.Length % 2 != 0)
                continue; // escaped — odd leading %
            var replacement = "";
            if (string.Equals(type, "t", StringComparison.Ordinal))
            {
                if (isSplitBin)
                    replacement = FormatTrackNumberWithPrintf(part, trackNumber);
            }
            else
            {
                // chdman.cpp:2780 Warning: encountered unknown format value '%s', ignoring
                Log.Logger.UserError(
                    "Warning: encountered unknown format value '{Type}', ignoring",
                    type
                );
            }

            if (!string.IsNullOrEmpty(replacement))
                formatted = formatted.Replace(full, replacement, StringComparison.Ordinal);
        }

        return formatted;
    }

    private static bool ChdmanTemplateContainsUnescapedTrackVariable(string template, bool isSplitBin)
    {
        var found = false;
        foreach (Match m in ChdmanVariablesRegex.Matches(template))
        {
            var leading = m.Groups["lead"].Value;
            var type = m.Groups["type"].Value;
            if (leading.Length % 2 != 0)
                continue;
            if (!string.Equals(type, "t", StringComparison.Ordinal))
            {
                Log.Logger.UserError(
                    "Warning: encountered unknown format value '{Type}', ignoring",
                    type
                );
                continue;
            }

            if (isSplitBin)
                found = true;
        }

        return found;
    }

    /// <summary>Normalizes a command name: strips leading <c>--</c> and maps aliases.</summary>
    private static string? NormalizeCommand(string? raw)
    {
        if (raw == null)
            return null;

        var cmd = raw.TrimStart('-');
        // Map legacy aliases
        return cmd switch
        {
            "h" or "?" or "help" => "help",
            _ => cmd
        };
    }

    private static readonly HashSet<string> ValueTakingOptions = new(StringComparer.Ordinal)
    {
        "--action", "--chs", "-chs", "--codecs", "--compression", "-c",
        "--hashes", "--hunk-size", "--hunksize", "-hs", "--ident", "-id",
        "--index", "-ix", "--input", "-i", "--inputbytes", "-ib",
        "--inputframes", "-if", "--inputhunks", "-ih", "--inputparent", "-ip",
        "--inputstartbyte", "-isb", "--inputstartframe", "-isf",
        "--inputstarthunk", "-ish", "--numprocessors", "-np", "--tasks", "-t",
        "--output", "-o", "--outputbin", "-ob", "--outputparent", "-op",
        "--result", "--sectorsize", "--size", "-s", "--ss", "--tag", "--template",
        "-tp", "--unit-size", "--unitsize", "-us", "--valuefile", "-vf",
        "--valuetext", "-vt"
    };

    /// <summary>Gets an input file path from a named <c>--input</c>/<c>-i</c> flag or a positional argument.</summary>
    private static string ParseInput(string[] args, int positionalIndex)
    {
        // Check for --input/-i flag first, but only for the primary input slot.
        if (positionalIndex == 0)
            for (var i = 0; i < args.Length - 1; i++)
                if (args[i] is "--input" or "-i")
                    return args[i + 1].Replace("\"", "");

        // Fall back to positional arguments, skipping option values.
        var pos = 0;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith('-'))
            {
                if (ValueTakingOptions.Contains(args[i]) && i + 1 < args.Length)
                    i++;
                continue;
            }

            if (pos == positionalIndex)
                return args[i].Replace("\"", "");

            pos++;
        }

        return "";
    }

    private static bool TryReadParentHeader(
        string command,
        string parentPath,
        out ChdHeaderInfo? header
    )
    {
        header = null;
        if (!File.Exists(parentPath))
        {
            Console.Error.WriteLine(
                $"Error: Unable to open output parent CHD '{parentPath}': file not found");
            Log.Logger.UserError(
                "{Command}: output parent CHD not found: {Path}",
                command,
                parentPath
            );
            return false;
        }

        var err = Chd.ReadHeader(parentPath, out header);
        if (err != ChdError.Chderrnone || header == null)
        {
            Console.Error.WriteLine(
                $"Error: Unable to open output parent CHD '{parentPath}': {err.GetMessage()}");
            Log.Logger.UserError(
                "{Command}: unable to read output parent CHD '{Path}': {Error}",
                command,
                parentPath,
                err.GetMessage()
            );
            return false;
        }

        return true;
    }

    /// <summary>
    ///     Resolves and validates an input slice (chdman <c>parse_input_start_end</c> parity).
    ///     An empty source with no explicit slice is passed through so the encoder reports the
    ///     library's standard empty-input error.
    /// </summary>
    private static bool TryResolveInputSlice(
        long fileLength,
        uint hunkBytes,
        long? inputStartBytes,
        long? inputStartHunk,
        long? inputLengthBytes,
        long? inputLengthHunks,
        out long inputStart,
        out long inputLength,
        out string? error
    )
    {
        inputStart = 0;
        inputLength = 0;
        error = null;
        try
        {
            if (inputStartBytes.HasValue)
                inputStart = inputStartBytes.Value;
            else if (inputStartHunk.HasValue)
                inputStart = checked(inputStartHunk.Value * hunkBytes);
        }
        catch (OverflowException)
        {
            error = "Input start offset is beyond end of input";
            return false;
        }

        long? requestedLength = null;
        try
        {
            if (inputLengthBytes.HasValue)
                requestedLength = inputLengthBytes.Value;
            else if (inputLengthHunks.HasValue)
                requestedLength = checked(inputLengthHunks.Value * hunkBytes);
        }
        catch (OverflowException)
        {
            error = "Input length is larger than available input from start offset";
            return false;
        }

        if (fileLength == 0 && inputStart == 0 && !requestedLength.HasValue)
        {
            inputLength = 0;
            return true;
        }

        if (inputStart < 0 || inputStart >= fileLength)
        {
            error = "Input start offset is beyond end of input";
            return false;
        }

        var remaining = fileLength - inputStart;
        if (requestedLength.HasValue)
        {
            if (requestedLength.Value < 0 || requestedLength.Value > remaining)
            {
                error = "Input length is larger than available input from start offset";
                return false;
            }

            inputLength = requestedLength.Value;
        }
        else
        {
            inputLength = remaining;
        }

        return true;
    }

    /// <summary>
    ///     Parses <c>--input</c>/<c>-i</c> and <c>--output</c>/<c>-o</c> named flags, falling back to
    ///     positional arguments. Returns (input, output, remainingOptions).
    /// </summary>
    private static (string? input, string? output, string[] rest) ParseCreateArgs(string[] args)
    {
        string? input = null;
        string? output = null;
        var rest = new List<string>();

        for (var i = 0; i < args.Length; i++)
            switch (args[i])
            {
                case "--input" or "-i" when i + 1 < args.Length:
                    input = args[++i].Replace("\"", "");
                    break;
                case "--output" or "-o" when i + 1 < args.Length:
                    output = args[++i].Replace("\"", "");
                    break;
                default:
                    rest.Add(args[i]);
                    break;
            }

        // Fall back to positional args, but only scan the LEADING non-option tokens.
        // Legacy style puts <input> <output> before any flags; anything after the first
        // '-'-prefixed token is an option or an option value and must not be stolen
        // (e.g. "--size 1048576" would otherwise lose its value to this fallback).
        var positionalIdx = 0;
        while (positionalIdx < rest.Count && !rest[positionalIdx].StartsWith('-'))
            positionalIdx++;

        if (input == null && positionalIdx > 0)
        {
            input = rest[0].Replace("\"", "");
            rest.RemoveAt(0);
            positionalIdx--;
        }

        if (output == null && positionalIdx > 0)
        {
            output = rest[0].Replace("\"", "");
            rest.RemoveAt(0);
        }

        // An explicitly empty argument (`-o ""`) is a missing path, not a valid one: passing it
        // through used to reach Path.GetDirectoryName("")/Directory.CreateDirectory("") and crash
        // with ArgumentException instead of printing the usage error.
        if (string.IsNullOrWhiteSpace(input))
            input = null;
        if (string.IsNullOrWhiteSpace(output))
            output = null;

        return (input, output, rest.ToArray());
    }

    /// <summary>Prints the main usage text in chdman style.</summary>
    private static void PrintUsage()
    {
        var exe = Path.GetFileNameWithoutExtension(Environment.GetCommandLineArgs()[0]);
        Log.Logger.Information("{Exe} - CHDSharp Compressed Hunks of Data (CHD) manager", exe);
        Log.Logger.Information("Usage:");
        Log.Logger.Information("   {Exe} info: displays information about a CHD", exe);
        Log.Logger.Information("   {Exe} verify: verifies a CHD's integrity", exe);
        Log.Logger.Information("   {Exe} createraw: create a raw CHD from the input file", exe);
        Log.Logger.Information(
            "   {Exe} createhd: create a hard disk CHD from the input file",
            exe
        );
        Log.Logger.Information("   {Exe} createcd: create a CD CHD from the input file", exe);
        Log.Logger.Information("   {Exe} createdvd: create a DVD CHD from the input file", exe);
        Log.Logger.Information(
            "   {Exe} createld: create a laserdisc CHD from the input file",
            exe
        );
        Log.Logger.Information("   {Exe} extractraw: extract raw file from a CHD input file", exe);
        Log.Logger.Information(
            "   {Exe} extracthd: extract raw hard disk file from a CHD input file",
            exe
        );
        Log.Logger.Information("   {Exe} extractcd: extract CD file from a CHD input file", exe);
        Log.Logger.Information("   {Exe} extractdvd: extract DVD file from a CHD input file", exe);
        Log.Logger.Information(
            "   {Exe} extractld: extract laserdisc AVI from a CHD input file",
            exe
        );
        Log.Logger.Information(
            "   {Exe} copy: copy data from one CHD to another of the same type",
            exe
        );
        Log.Logger.Information("   {Exe} addmeta: add metadata to the CHD", exe);
        Log.Logger.Information("   {Exe} delmeta: remove metadata from the CHD", exe);
        Log.Logger.Information(
            "   {Exe} dumpmeta: dump metadata from the CHD to stdout or to a file",
            exe
        );
        Log.Logger.Information("   {Exe} listtemplates: list hard disk templates", exe);
        Log.Logger.Information("");
        Log.Logger.Information("For help with any command, run:");
        Log.Logger.Information("   {Exe} help <command>", exe);
    }

    /// <summary>Prints detailed help for a specific command.</summary>
    private static void PrintCommandHelp(string command)
    {
        var cmd = NormalizeCommand(command) ?? command;
        var exe = Path.GetFileNameWithoutExtension(Environment.GetCommandLineArgs()[0]);
        switch (cmd)
        {
            case "info":
                Log.Logger.Information("{Exe} info --input <file> [--verbose]", exe);
                Log.Logger.Information("  Displays information about a CHD file.");
                Log.Logger.Information("  --input, -i    Input CHD file (required)");
                Log.Logger.Information("  --verbose, -v  Additional information");
                break;
            case "verify":
                Log.Logger.Information(
                    "{Exe} verify --input <file> [--inputparent <file>] [--fix]",
                    exe
                );
                Log.Logger.Information("  Verifies a CHD's integrity.");
                Log.Logger.Information("  --input, -i        Input CHD file (required)");
                Log.Logger.Information("  --inputparent, -ip Parent CHD file");
                Log.Logger.Information("  --fix, -f          Fix mismatched SHA-1 header fields");
                break;
            case "createraw" or "create":
                Log.Logger.Information(
                    "{Exe} createraw --output <file> --input <file> [options]",
                    exe
                );
                Log.Logger.Information("  Create a raw CHD from the input file.");
                Log.Logger.Information("  --output, -o         Output CHD file (required)");
                Log.Logger.Information("  --input, -i          Input file (required)");
                Log.Logger.Information("  --outputparent, -op  Output parent CHD");
                Log.Logger.Information(
                    "  --compression, -c    Codecs (default: lzma,zlib,huff,flac)"
                );
                Log.Logger.Information("  --hunksize, -hs      Hunk size in bytes");
                Log.Logger.Information("  --unitsize, -us      Unit size in bytes");
                Log.Logger.Information(
                    "  --inputstartbyte, -isb  Starting byte offset within input"
                );
                Log.Logger.Information(
                    "  --inputstarthunk, -ish  Starting hunk offset within input"
                );
                Log.Logger.Information("  --inputbytes, -ib    Effective length of input in bytes");
                Log.Logger.Information("  --inputhunks, -ih    Effective length of input in hunks");
                Log.Logger.Information("  --numprocessors, -np Parallel workers");
                Log.Logger.Information("  --dvd, -d            Force DVD metadata");
                Log.Logger.Information("  --force, -f          Overwrite existing output");
                Log.Logger.Information("  --verbose, -v        Per-hunk compression logging");
                break;
            case "createhd":
                Log.Logger.Information(
                    "{Exe} createhd --output <file> [--input <file>] [options]",
                    exe
                );
                Log.Logger.Information(
                    "  Create a hard disk CHD. If --input is omitted, creates a blank zero-filled image."
                );
                Log.Logger.Information("  --output, -o         Output CHD file (required)");
                Log.Logger.Information(
                    "  --input, -i          Input file (optional; omit for blank)"
                );
                Log.Logger.Information("  --outputparent, -op  Output parent CHD");
                Log.Logger.Information(
                    "  --size, -s           Size of blank image (supports K/M/G suffixes)"
                );
                Log.Logger.Information(
                    "  --chs, -chs          CHS geometry: cylinders,heads,sectors"
                );
                Log.Logger.Information(
                    "  --sectorsize, -ss    Sector size in bytes (default: 512)"
                );
                Log.Logger.Information("  --ident, -id         512-byte ATA IDENTIFY DEVICE file");
                Log.Logger.Information("  --compression, -c    Codecs (default: none for blank)");
                Log.Logger.Information("  --hunksize, -hs      Hunk size in bytes");
                Log.Logger.Information("  --template, -tp      Hard disk template ID");
                Log.Logger.Information(
                    "  --inputstartbyte, -isb  Starting byte offset within input"
                );
                Log.Logger.Information(
                    "  --inputstarthunk, -ish  Starting hunk offset within input"
                );
                Log.Logger.Information("  --inputbytes, -ib    Effective length of input in bytes");
                Log.Logger.Information("  --inputhunks, -ih    Effective length of input in hunks");
                Log.Logger.Information("  --numprocessors, -np Parallel workers");
                Log.Logger.Information("  --force, -f          Overwrite existing output");
                Log.Logger.Information("  --verbose, -v        Per-hunk compression logging");
                break;
            case "createcd":
                Log.Logger.Information(
                    "{Exe} createcd --output <file> --input <file> [options]",
                    exe
                );
                Log.Logger.Information("  Create a CD CHD from CUE/GDI/ISO/TOC/NRG input.");
                Log.Logger.Information("  --output, -o         Output CHD file (required)");
                Log.Logger.Information(
                    "  --input, -i          Input file (required): .cue, .gdi, .iso, .toc, .nrg, .cdr, .toast"
                );
                Log.Logger.Information("  --outputparent, -op  Output parent CHD");
                Log.Logger.Information("  --compression, -c    Codecs (default: cdlz,cdzl,cdfl)");
                Log.Logger.Information("  --hunksize, -hs      Hunk size in bytes");
                Log.Logger.Information("  --numprocessors, -np Parallel workers");
                Log.Logger.Information("  --force, -f          Overwrite existing output");
                Log.Logger.Information("  --verbose, -v        Per-hunk compression logging");
                break;
            case "createdvd":
                Log.Logger.Information(
                    "{Exe} createdvd --output <file> --input <file> [options]",
                    exe
                );
                Log.Logger.Information("  Create a DVD CHD from the input file.");
                Log.Logger.Information("  --output, -o         Output CHD file (required)");
                Log.Logger.Information(
                    "  --input, -i          Input file (required): typically .iso"
                );
                Log.Logger.Information("  --outputparent, -op  Output parent CHD");
                Log.Logger.Information(
                    "  --compression, -c    Codecs (default: lzma,zlib,huff,flac)"
                );
                Log.Logger.Information("  --hunksize, -hs      Hunk size in bytes");
                Log.Logger.Information(
                    "  --inputstartbyte, -isb  Starting byte offset within input"
                );
                Log.Logger.Information(
                    "  --inputstarthunk, -ish  Starting hunk offset within input"
                );
                Log.Logger.Information("  --inputbytes, -ib    Effective length of input in bytes");
                Log.Logger.Information("  --inputhunks, -ih    Effective length of input in hunks");
                Log.Logger.Information("  --numprocessors, -np Parallel workers");
                Log.Logger.Information("  --force, -f          Overwrite existing output");
                Log.Logger.Information("  --verbose, -v        Per-hunk compression logging");
                break;
            case "createld":
                Log.Logger.Information(
                    "{Exe} createld --output <file> --input <file> [options]",
                    exe
                );
                Log.Logger.Information("  Create a laserdisc CHD from an AVI file.");
                Log.Logger.Information("  --output, -o             Output CHD file (required)");
                Log.Logger.Information("  --input, -i              Input AVI file (required)");
                Log.Logger.Information("  --outputparent, -op      Output parent CHD");
                Log.Logger.Information("  --compression, -c        Codecs (default: avhu)");
                Log.Logger.Information("  --inputstartframe, -isf  Starting frame");
                Log.Logger.Information("  --inputframes, -if       Frame count");
                Log.Logger.Information("  --hunksize, -hs          Hunk size in bytes");
                Log.Logger.Information("  --numprocessors, -np     Parallel workers");
                Log.Logger.Information("  --force, -f              Overwrite existing output");
                Log.Logger.Information("  --verbose, -v            Per-hunk compression logging");
                break;
            case "extractraw":
                Log.Logger.Information(
                    "{Exe} extractraw --output <file> --input <file> [options]",
                    exe
                );
                Log.Logger.Information("  Extract raw file from a CHD input file.");
                Log.Logger.Information("  --output, -o             Output file (required)");
                Log.Logger.Information("  --input, -i              Input CHD file (required)");
                Log.Logger.Information("  --inputparent, -ip       Parent CHD file");
                Log.Logger.Information("  --inputstartbyte, -isb   Starting byte offset");
                Log.Logger.Information("  --inputstarthunk, -ish   Starting hunk offset");
                Log.Logger.Information("  --inputbytes, -ib        Byte count to extract");
                Log.Logger.Information("  --inputhunks, -ih        Hunk count to extract");
                Log.Logger.Information("  --force, -f              Overwrite existing output");
                break;
            case "extracthd":
                Log.Logger.Information(
                    "{Exe} extracthd --output <file> --input <file> [options]",
                    exe
                );
                Log.Logger.Information("  Extract raw hard disk file from a CHD input file.");
                Log.Logger.Information("  (Same options as extractraw)");
                break;
            case "extractcd":
                Log.Logger.Information(
                    "{Exe} extractcd --output <file> --input <file> [options]",
                    exe
                );
                Log.Logger.Information("  Extract CD file from a CHD input file.");
                Log.Logger.Information("  --output, -o          Output CUE file (required)");
                Log.Logger.Information("  --input, -i           Input CHD file (required)");
                Log.Logger.Information("  --outputbin, -ob      Output BIN file name");
                Log.Logger.Information("  --splitbin, -sb       One binary file per track");
                Log.Logger.Information("  --inputparent, -ip    Parent CHD file");
                Log.Logger.Information("  --force, -f           Overwrite existing output");
                break;
            case "extractdvd":
                Log.Logger.Information(
                    "{Exe} extractdvd --output <file> --input <file> [options]",
                    exe
                );
                Log.Logger.Information("  Extract DVD file from a CHD input file.");
                Log.Logger.Information("  (Same options as extractraw)");
                break;
            case "extractld":
                Log.Logger.Information(
                    "{Exe} extractld --output <file> --input <file> [options]",
                    exe
                );
                Log.Logger.Information("  Extract laserdisc AVI from a CHD input file.");
                Log.Logger.Information("  --output, -o              Output AVI file (required)");
                Log.Logger.Information("  --input, -i               Input CHD file (required)");
                Log.Logger.Information("  --inputparent, -ip        Parent CHD file");
                Log.Logger.Information("  --inputstartframe, -isf   Starting frame");
                Log.Logger.Information("  --inputframes, -if        Frame count");
                Log.Logger.Information("  --force, -f               Overwrite existing output");
                break;
            case "copy":
                Log.Logger.Information("{Exe} copy --output <file> --input <file> [options]", exe);
                Log.Logger.Information("  Copy data from one CHD to another of the same type.");
                Log.Logger.Information("  --output, -o         Output CHD file (required)");
                Log.Logger.Information("  --input, -i          Input CHD file (required)");
                Log.Logger.Information("  --inputparent, -ip   Source parent CHD");
                Log.Logger.Information("  --outputparent, -op  Output parent CHD");
                Log.Logger.Information("  --compression, -c    Codecs");
                Log.Logger.Information("  --hunksize, -hs      Hunk size in bytes");
                Log.Logger.Information(
                    "  --inputstartbyte, -isb  Starting byte offset within input"
                );
                Log.Logger.Information(
                    "  --inputstarthunk, -ish  Starting hunk offset within input"
                );
                Log.Logger.Information("  --inputbytes, -ib    Effective length of input in bytes");
                Log.Logger.Information("  --inputhunks, -ih    Effective length of input in hunks");
                Log.Logger.Information("  --numprocessors, -np Parallel workers");
                Log.Logger.Information("  --no-upgrade         Preserve legacy metadata tags");
                Log.Logger.Information("  --force, -f          Overwrite existing output");
                Log.Logger.Information("  --verbose, -v        Per-hunk compression logging");
                break;
            case "addmeta":
                Log.Logger.Information(
                    "{Exe} addmeta --input <file> --tag <tag> [--index <n>] (--valuetext <text> | --valuefile <file>)",
                    exe
                );
                Log.Logger.Information("  Add metadata to the CHD.");
                Log.Logger.Information("  --input, -i        Input CHD file (required)");
                Log.Logger.Information("  --tag, -t          4-character metadata tag (required)");
                Log.Logger.Information("  --index, -ix       Indexed instance of this tag");
                Log.Logger.Information("  --valuetext, -vt   Text value");
                Log.Logger.Information("  --valuefile, -vf   File containing data");
                Log.Logger.Information("  --nochecksum, -nocs  Exclude from combined SHA-1");
                break;
            case "delmeta":
                Log.Logger.Information(
                    "{Exe} delmeta --input <file> --tag <tag> [--index <n>]",
                    exe
                );
                Log.Logger.Information("  Remove metadata from the CHD.");
                Log.Logger.Information("  --input, -i        Input CHD file (required)");
                Log.Logger.Information("  --tag, -t          4-character metadata tag (required)");
                Log.Logger.Information("  --index, -ix       Indexed instance of this tag");
                break;
            case "dumpmeta":
                Log.Logger.Information(
                    "{Exe} dumpmeta --input <file> --tag <tag> [--output <file>] [--index <n>]",
                    exe
                );
                Log.Logger.Information("  Dump metadata from the CHD to stdout or to a file.");
                Log.Logger.Information("  --input, -i        Input CHD file (required)");
                Log.Logger.Information("  --tag, -t          4-character metadata tag (required)");
                Log.Logger.Information("  --output, -o       Output file for binary data");
                Log.Logger.Information("  --index, -ix       Indexed instance of this tag");
                Log.Logger.Information("  --force, -f        Overwrite existing output");
                break;
            case "listtemplates":
                Log.Logger.Information("{Exe} listtemplates", exe);
                Log.Logger.Information("  List built-in hard disk geometry templates.");
                break;
            case "random":
                Log.Logger.Information("{Exe} random <file>", exe);
                Log.Logger.Information(
                    "  Random-access stress test: reads random hunks from the CHD."
                );
                Log.Logger.Information("  <file>  Input CHD file (positional or --input/-i, required)");
                break;
            case "list":
                Log.Logger.Information("{Exe} list --input <file>", exe);
                Log.Logger.Information("  Lists all metadata entries in the CHD.");
                Log.Logger.Information("  --input, -i    Input CHD file (required)");
                break;
            case "parent":
                Log.Logger.Information("{Exe} parent --input <file>", exe);
                Log.Logger.Information(
                    "  Displays the parent SHA-1 hash for a child (differential) CHD."
                );
                Log.Logger.Information("  --input, -i    Input CHD file (required)");
                break;
            case "toc":
                Log.Logger.Information("{Exe} toc --input <file>", exe);
                Log.Logger.Information(
                    "  Displays the table of contents (track layout) for a CD CHD."
                );
                Log.Logger.Information("  --input, -i    Input CHD file (required)");
                break;
            case "cue":
                Log.Logger.Information("{Exe} cue --input <file> [--output <file>]", exe);
                Log.Logger.Information("  Generates a CUE sheet for a CD CHD.");
                Log.Logger.Information("  --input, -i    Input CHD file (required)");
                Log.Logger.Information("  --output, -o   Output CUE file (default: stdout)");
                break;
            case "classify":
                Log.Logger.Information("{Exe} classify --input <file>", exe);
                Log.Logger.Information(
                    "  Classifies the CHD type (CD, DVD, HDD, Laserdisc, etc.)."
                );
                Log.Logger.Information("  --input, -i    Input CHD file (required)");
                break;
            case "detect":
                Log.Logger.Information("{Exe} detect --input <file>", exe);
                Log.Logger.Information("  Detects the platform/region for a CD CHD.");
                Log.Logger.Information("  --input, -i    Input CHD file (required)");
                break;
            case "hash":
                Log.Logger.Information(
                    "{Exe} hash --input <file> [--hashes sha1,sha256,crc32,xxh3] [--result text|json|sfv] [--tracks]",
                    exe
                );
                Log.Logger.Information(
                    "  Computes content hashes over the CHD's decompressed data."
                );
                Log.Logger.Information("  --input, -i        Input CHD file (required)");
                Log.Logger.Information(
                    "  --hashes           Comma-separated hash types (default: sha1)"
                );
                Log.Logger.Information(
                    "  --result           Output format: text, json, sfv (default: text)"
                );
                Log.Logger.Information("  --tracks           Compute per-track hashes (CD only)");
                break;
            case "batch":
                Log.Logger.Information(
                    "{Exe} batch --input <dir> --output <dir> [--compression <codecs>] [--numprocessors <n>]",
                    exe
                );
                Log.Logger.Information(
                    "  Batch create/extract: processes all matching files in a directory."
                );
                Log.Logger.Information("  --input, -i        Input directory (required)");
                Log.Logger.Information("  --output, -o       Output directory (required)");
                Log.Logger.Information("  --compression, -c  Codecs for create mode");
                Log.Logger.Information("  --numprocessors, -np Parallel workers");
                break;
            default:
                Log.Logger.Information(
                    "Unknown command: {Command}. Run '{Exe} help' for a list of commands.",
                    command,
                    exe
                );
                break;
        }
    }

    /// <summary>Creates a DVD CHD from an input file (ISO). Forces DVD metadata and 2048-byte unit size.</summary>
    private static bool CreateDvdTest(string inputPath, string outputPath, string[] options)
    {
        var log = Log.Logger;
        if (!File.Exists(inputPath))
        {
            log.UserError("createdvd: input file not found: {Path}", inputPath);
            return false;
        }

        var hunkBytes = 4096u;
        var unitBytes = 2048u;
        string? codecs = null;
        string? parentPath = null;
        var verbose = false;
        var force = false;
        int? taskCount = null;
        var dvdDummy = false;
        int? templateDummy = null;
        long? inputStartBytes = null;
        long? inputLengthBytes = null;
        long? inputStartHunk = null;
        long? inputLengthHunks = null;
        long? inputStartFrame = null;
        long? inputLengthFrames = null;
        if (
            !TryParseOptions(
                "createdvd",
                options,
                ref hunkBytes,
                ref unitBytes,
                ref codecs,
                ref parentPath,
                ref verbose,
                ref taskCount,
                ref dvdDummy,
                ref templateDummy,
                ref inputStartBytes,
                ref inputLengthBytes,
                ref force,
                ref inputStartHunk,
                ref inputLengthHunks,
                ref inputStartFrame,
                ref inputLengthFrames
            )
        )
            return false;

        if (File.Exists(outputPath) && !force)
        {
            Console.Error.WriteLine($"Error: file already exists ({outputPath})");
            Console.Error.WriteLine("Use --force (or -f) to force overwriting");
            log.UserError(
                "Output file already exists: {Path} (use --force to overwrite)",
                outputPath
            );
            return false;
        }

        // chdman.cpp:2256 parse_hunk_size for createdvd: required=2048 default=4096
        var hunkExplicitDvd = options.Contains("--hunksize") || options.Contains("-hs") ||
                              options.Contains("--hunk-size");
        ChdHeaderInfo? parentHdrDvd = null;
        if (
            parentPath != null
            && !TryReadParentHeader("createdvd", parentPath, out parentHdrDvd)
        )
            return false;

        if (parentHdrDvd != null && parentHdrDvd.UnitBytes != 2048)
        {
            Console.Error.WriteLine(
                $"Error: Output parent CHD sector size {parentHdrDvd.UnitBytes} bytes does not match DVD-ROM sector size 2048 bytes");
            log.UserError(
                "Output parent CHD sector size {ParentUnit} bytes does not match DVD-ROM sector size 2048 bytes",
                parentHdrDvd.UnitBytes);
            return false;
        }

        if (hunkExplicitDvd && parentHdrDvd != null && parentHdrDvd.HunkBytes != hunkBytes)
        {
            Console.Error.WriteLine(
                $"Error: Specified hunk size {hunkBytes} bytes does not match output parent CHD hunk size {parentHdrDvd.HunkBytes} bytes");
            log.UserError(
                "Specified hunk size {Hunk} bytes does not match output parent CHD hunk size {ParentHunk} bytes",
                hunkBytes, parentHdrDvd.HunkBytes);
            return false;
        }

        if (!hunkExplicitDvd && parentHdrDvd != null)
            hunkBytes = parentHdrDvd.HunkBytes;

        if (hunkBytes < 16)
        {
            Console.Error.WriteLine("Error: Invalid hunk size (minimum 16)");
            log.UserError("Invalid hunk size {Hunk} (minimum 16)", hunkBytes);
            return false;
        }

        if (hunkBytes > 1024 * 1024)
        {
            Console.Error.WriteLine("Error: Invalid hunk size (maximum 1048576)");
            log.UserError("Invalid hunk size {Hunk} (maximum 1048576)", hunkBytes);
            return false;
        }

        if (hunkBytes % 2048 != 0)
        {
            Console.Error.WriteLine($"Error: Hunk size {hunkBytes} bytes is not a whole multiple of 2048");
            log.UserError("Hunk size {Hunk} bytes is not a whole multiple of {Unit}", hunkBytes, 2048);
            return false;
        }

        codecs ??= "lzma,zlib,huff,flac";
        unitBytes = 2048;

        // Open the source once and report unavailable media / unreadable input as a user error
        // instead of a defect report (e.g. a removable drive that disappears after File.Exists).
        FileStream input;
        try
        {
            input = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.UserError("createdvd failed: {Message}", ex.Message);
            return false;
        }

        using (input)
        {
            long resolvedStart;
            long resolvedLength;

            // chdman.cpp:2262 - (input_end - input_start) % 2048
            {
                if (
                    !TryResolveInputSlice(
                        input.Length,
                        hunkBytes,
                        inputStartBytes,
                        inputStartHunk,
                        inputLengthBytes,
                        inputLengthHunks,
                        out resolvedStart,
                        out resolvedLength,
                        out var sliceError
                    )
                )
                {
                    Console.Error.WriteLine($"Error: {sliceError}");
                    log.UserError("{Message}", sliceError!);
                    return false;
                }

                if (resolvedLength % 2048 != 0)
                {
                    Console.Error.WriteLine(
                        $"Error: Data size {BigintString((ulong)resolvedLength)} is not divisible by sector size 2048");
                    log.UserError(
                        "Data size {Size} is not divisible by sector size 2048",
                        (ulong)resolvedLength);
                    return false;
                }
            }

            try
            {
                var codecTags = ChdCodecs.ParseCodecTags(codecs);
                log.Information(
                    "Creating DVD CHD: {Input} -> {Output}  (hunk {Hunk}B, unit {Unit}B, codecs {Codecs}{Parent}{Tasks})",
                    Path.GetFileName(inputPath),
                    outputPath,
                    hunkBytes,
                    unitBytes,
                    string.Join(",", codecTags.Select(CodecTags.ToString)),
                    parentPath != null ? $", parent {Path.GetFileName(parentPath)}" : "",
                    taskCount.HasValue ? $", {taskCount} tasks" : ""
                );

                var logger = new EncodeProgressLogger(verbose);
                // DVD metadata must ALWAYS be written - createdvd exists to stamp the 'DVD ' tag.
                var encodeOptions = logger.Options;
                if (taskCount.HasValue)
                    encodeOptions.TaskCount = taskCount;

                if (parentPath != null)
                    encodeOptions.ParentPath = parentPath;

                if (inputStartBytes.HasValue || inputStartHunk.HasValue)
                    encodeOptions.InputStartBytes = resolvedStart;

                if (inputLengthBytes.HasValue || inputLengthHunks.HasValue)
                    encodeOptions.InputLengthBytes = resolvedLength;

                encodeOptions.Metadata = [MetadataWriter.BuildDvdMetadata()];

                ChdEncoder.EncodeRaw(
                    input,
                    outputPath,
                    hunkBytes,
                    unitBytes,
                    codecTags,
                    encodeOptions
                );
                logger.LogSummary();
                log.Information("  Created {Size:N0} bytes", new FileInfo(outputPath).Length);
                VerifyResultChd(outputPath, parentPath);
                return true;
            }
            catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException or ArgumentException)
            {
                log.UserError("createdvd failed: {Message}", ex.Message);
                return false;
            }
            catch (Exception ex)
                when (ex is IOException or UnauthorizedAccessException)
            {
                log.Warning("createdvd failed: {Message}", ex.Message);
                return false;
            }
        }
    }

    /// <summary>
    ///     Extracts raw data from a CHD file to an output file, with optional partial extraction
    ///     via byte (<c>--inputstartbyte</c>/<c>--inputbytes</c>) or hunk (<c>--inputstarthunk</c>/<c>--inputhunks</c>)
    ///     ranges.
    /// </summary>
    private static bool ExtractRawTest(string inputPath, string outputPath, string[] options)
    {
        var log = Log.Logger;
        if (!File.Exists(inputPath))
        {
            log.UserError("extractraw: input file not found: {Path}", inputPath);
            return false;
        }

        string? parentPath = null;
        var force = false;
        long? startByte = null;
        long? lengthBytes = null;
        long? startHunk = null;
        long? lengthHunks = null;
        var extractRawSeen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < options.Length; i++)
        {
            var arg = options[i];
            if (string.IsNullOrEmpty(arg) || arg[0] != '-')
            {
                log.UserError("Error: Expected option, not parameter");
                PrintCommandHelp("extractraw");
                return false;
            }

            string canonical;
            bool hasParam;
            switch (arg)
            {
                case "--inputparent" or "-ip":
                    canonical = "inputparent";
                    hasParam = true;
                    break;
                case "--inputstartbyte" or "-isb":
                    canonical = "inputstartbyte";
                    hasParam = true;
                    break;
                case "--inputbytes" or "-ib":
                    canonical = "inputbytes";
                    hasParam = true;
                    break;
                case "--inputstarthunk" or "-ish":
                    canonical = "inputstarthunk";
                    hasParam = true;
                    break;
                case "--inputhunks" or "-ih":
                    canonical = "inputhunks";
                    hasParam = true;
                    break;
                case "--force" or "-f":
                    canonical = "force";
                    hasParam = false;
                    break;
                default:
                    log.UserError("Error: Option '{Option}' not valid for this command", arg);
                    PrintCommandHelp("extractraw");
                    return false;
            }

            if (extractRawSeen.Contains(canonical))
            {
                log.UserError("Error: Multiple parameters of the same type specified");
                PrintCommandHelp("extractraw");
                return false;
            }

            if (hasParam)
            {
                if (i + 1 >= options.Length || (!string.IsNullOrEmpty(options[i + 1]) && options[i + 1][0] == '-'))
                {
                    log.UserError("Error: Option is missing parameter");
                    PrintCommandHelp("extractraw");
                    return false;
                }

                var param = options[++i];
                switch (canonical)
                {
                    case "inputparent": parentPath = param.Replace("\"", ""); break;
                    case "inputstartbyte":
                        if (!TryParseSizeWithSuffix(param, out long sb) || sb < 0)
                        {
                            log.UserError("Invalid input start byte: {Value}", param);
                            return false;
                        }

                        startByte = sb;
                        break;
                    case "inputbytes":
                        if (!TryParseSizeWithSuffix(param, out long ib) || ib <= 0)
                        {
                            log.UserError("Invalid input bytes: {Value}", param);
                            return false;
                        }

                        lengthBytes = ib;
                        break;
                    case "inputstarthunk":
                        if (!TryParseSizeWithSuffix(param, out long sh) || sh < 0)
                        {
                            log.UserError("Invalid input start hunk: {Value}", param);
                            return false;
                        }

                        startHunk = sh;
                        break;
                    case "inputhunks":
                        if (!TryParseSizeWithSuffix(param, out long ih) || ih <= 0)
                        {
                            log.UserError("Invalid input hunks: {Value}", param);
                            return false;
                        }

                        lengthHunks = ih;
                        break;
                }
            }
            else
            {
                force = true;
            }

            extractRawSeen.Add(canonical);
        }

        if (startByte.HasValue && startHunk.HasValue)
        {
            log.UserError("Error: Start offset cannot be specified in both bytes and hunks");
            PrintCommandHelp("extractraw");
            return false;
        }

        if (lengthBytes.HasValue && lengthHunks.HasValue)
        {
            log.UserError("Error: Length cannot be specified in both bytes and hunks");
            PrintCommandHelp("extractraw");
            return false;
        }

        if (File.Exists(outputPath) && !force)
        {
            Console.Error.WriteLine($"Error: file already exists ({outputPath})");
            Console.Error.WriteLine("Use --force (or -f) to force overwriting");
            log.UserError(
                "Output file already exists: {Path} (use --force to overwrite)",
                outputPath
            );
            return false;
        }

        try
        {
            var err =
                parentPath != null
                    ? ChdFile.Open(inputPath, parentPath, out var chd)
                    : ChdFile.Open(inputPath, out chd);
            if (err != ChdError.Chderrnone || chd == null)
            {
                log.Warning("Open failed: {Error}", err);
                return false;
            }

            using (chd)
            {
                // chdman extractraw prefers bytes if both set, but we have already rejected the both case above,
                // so keep original precedence logic for single value.
                ulong readStart;
                if (startByte.HasValue)
                {
                    readStart = (ulong)startByte.Value;
                }
                else if (startHunk.HasValue)
                {
                    var startHunkValue = (ulong)startHunk.Value;
                    if (chd.HunkBytes == 0 || startHunkValue > chd.TotalBytes / chd.HunkBytes)
                    {
                        Console.Error.WriteLine("Error: Input start offset is beyond end of input");
                        log.UserError("Input start offset is beyond end of input");
                        return false;
                    }

                    readStart = startHunkValue * chd.HunkBytes;
                }
                else
                {
                    readStart = 0;
                }

                if (readStart >= chd.TotalBytes)
                {
                    Console.Error.WriteLine("Error: Input start offset is beyond end of input");
                    log.UserError("Input start offset is beyond end of input");
                    return false;
                }

                ulong readLength;
                if (lengthBytes.HasValue)
                {
                    readLength = (ulong)lengthBytes.Value;
                }
                else if (lengthHunks.HasValue)
                {
                    var lengthHunksValue = (ulong)lengthHunks.Value;
                    if (
                        chd.HunkBytes == 0
                        || lengthHunksValue > (chd.TotalBytes - readStart) / chd.HunkBytes
                    )
                    {
                        Console.Error.WriteLine(
                            "Error: Input length is larger than available input from start offset");
                        log.UserError(
                            "Input length is larger than available input from start offset");
                        return false;
                    }

                    readLength = lengthHunksValue * chd.HunkBytes;
                }
                else
                {
                    readLength = chd.TotalBytes - readStart;
                }

                if (readLength > chd.TotalBytes - readStart)
                {
                    Console.Error.WriteLine("Error: Input length is larger than available input from start offset");
                    log.UserError("Input length is larger than available input from start offset");
                    return false;
                }

                log.Information(
                    "Extracting: {Input} -> {Output}  ({Bytes:N0} bytes from offset {Start:N0})",
                    Path.GetFileName(inputPath),
                    outputPath,
                    readLength,
                    readStart
                );

                var tempPath = outputPath + ".tmp";
                try
                {
                    using (var fs = new FileStream(
                        tempPath,
                        FileMode.Create,
                        FileAccess.Write,
                        FileShare.None,
                        1024 * 1024
                    ))
                    {
                        var buf = new byte[chd.HunkBytes];
                        var remaining = readLength;
                        var offset = readStart;
                        while (remaining > 0)
                        {
                            var chunk = (int)Math.Min((ulong)buf.Length, remaining);
                            err = chd.Read(offset, buf, 0, chunk);
                            if (err != ChdError.Chderrnone)
                            {
                                log.Warning("  Read(offset={Offset}) => {Error}", offset, err);
                                return false;
                            }

                            fs.Write(buf, 0, chunk);
                            offset += (ulong)chunk;
                            remaining -= (ulong)chunk;
                        }
                    }

                    File.Move(tempPath, outputPath, true);
                }
                catch (Exception ex)
                {
                    Log.Logger.Debug(ex, "Extract staging failed for {Output}", outputPath);
                    throw;
                }
                finally
                {
                    try
                    {
                        if (File.Exists(tempPath))
                            File.Delete(tempPath);
                    }
                    catch (Exception cleanupEx)
                    {
                        Log.Logger.Debug(cleanupEx, "Best-effort temp cleanup failed for {Path}", tempPath);
                    }
                }

                log.Information("  Extracted {Size:N0} bytes", readLength);
                return true;
            }
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            log.Warning("extractraw failed: {Message}", ex.Message);
            return false;
        }
    }

    /// <summary>Extracts a CD CHD to BIN/CUE (or ISO for DVD-mode CHDs), with optional --outputbin and --splitbin support.</summary>
    private static bool ExtractCdTest(string inputPath, string outputPath, string[] options)
    {
        var log = Log.Logger;
        if (!File.Exists(inputPath))
        {
            log.UserError("extractcd: input file not found: {Path}", inputPath);
            return false;
        }

        if (string.IsNullOrWhiteSpace(outputPath))
        {
            Console.Error.WriteLine("Error: Required parameters missing");
            log.UserError("extractcd requires --input <file> --output <file>");
            return false;
        }

        string? parentPath = null;
        string? binPath = null;
        var splitBin = false;
        var force = false;
        var cooked = true;
        var extractCdSeen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < options.Length; i++)
        {
            var arg = options[i];
            if (string.IsNullOrEmpty(arg) || arg[0] != '-')
            {
                log.UserError("Error: Expected option, not parameter");
                PrintCommandHelp("extractcd");
                return false;
            }

            string canonical;
            bool hasParam;
            switch (arg)
            {
                case "--inputparent" or "-ip":
                    canonical = "inputparent";
                    hasParam = true;
                    break;
                case "--outputbin" or "-ob":
                    canonical = "outputbin";
                    hasParam = true;
                    break;
                case "--splitbin" or "-sb":
                    canonical = "splitbin";
                    hasParam = false;
                    break;
                case "--cooked":
                    canonical = "cooked";
                    hasParam = false;
                    break;
                case "--raw" or "--raw-frames":
                    canonical = "raw";
                    hasParam = false;
                    break;
                case "--force" or "-f":
                    canonical = "force";
                    hasParam = false;
                    break;
                default:
                    log.UserError("Error: Option '{Option}' not valid for this command", arg);
                    PrintCommandHelp("extractcd");
                    return false;
            }

            // chdman.cpp:3502 duplicate check; cooked/raw are aliases for same underlying flag
            var dupKey = string.Equals(canonical, "raw", StringComparison.OrdinalIgnoreCase) ? "cooked" : canonical;
            if (extractCdSeen.Contains(dupKey))
            {
                log.UserError("Error: Multiple parameters of the same type specified");
                PrintCommandHelp("extractcd");
                return false;
            }

            if (hasParam)
            {
                if (i + 1 >= options.Length || (!string.IsNullOrEmpty(options[i + 1]) && options[i + 1][0] == '-'))
                {
                    log.UserError("Error: Option is missing parameter");
                    PrintCommandHelp("extractcd");
                    return false;
                }

                var param = options[++i];
                switch (canonical)
                {
                    case "inputparent":
                        parentPath = param.Replace("\"", "");
                        break;
                    case "outputbin":
                        if (param.Contains('"'))
                        {
                            Console.Error.WriteLine($"Output bin filename ({param}) must not contain quotation marks");
                            log.UserError("Output bin filename ({Param}) must not contain quotation marks", param);
                            return false;
                        }

                        binPath = param;
                        break;
                }
            }
            else
            {
                switch (canonical)
                {
                    case "splitbin": splitBin = true; break;
                    case "cooked": cooked = true; break;
                    case "raw": cooked = false; break;
                    case "force": force = true; break;
                }
            }

            extractCdSeen.Add(dupKey);
            if (!string.Equals(canonical, dupKey, StringComparison.OrdinalIgnoreCase)) extractCdSeen.Add(canonical);
        }

        if (File.Exists(outputPath) && !force)
        {
            Console.Error.WriteLine($"Error: file already exists ({outputPath})");
            Console.Error.WriteLine("Use --force (or -f) to force overwriting");
            log.UserError(
                "Output file already exists: {Path} (use --force to overwrite)",
                outputPath
            );
            return false;
        }

        try
        {
            var err =
                parentPath != null
                    ? ChdFile.Open(inputPath, parentPath, out var chd)
                    : ChdFile.Open(inputPath, out chd);
            if (err != ChdError.Chderrnone || chd == null)
            {
                log.Warning("Open failed: {Error}", err);
                return false;
            }

            using (chd)
            {
                var outputDir = Path.GetDirectoryName(outputPath) ?? ".";
                var baseName = Path.GetFileNameWithoutExtension(outputPath);

                // chdman.cpp:2658 MODE_* = .cue->CUEBIN, .gdi->GDI, else NORMAL (.toc)
                var outputExt = Path.GetExtension(outputPath);
                var isGdiMode = outputExt.Equals(".gdi", StringComparison.OrdinalIgnoreCase);
                var isTocMode = !isGdiMode && !outputExt.Equals(".cue", StringComparison.OrdinalIgnoreCase);
                var effectiveSplitBin = isGdiMode || splitBin || (chd.IsGdRom && !isGdiMode && !isTocMode);
                // MODE_NORMAL (.toc) is fully supported via GenerateTocFileContents / ExtractToc

                // --outputbin %t handling (chdman.cpp:2748-2797) + quotation check (chdman.cpp:2714)
                if (binPath?.Contains('"') == true)
                {
                    Console.Error.WriteLine($"Output bin filename ({binPath}) must not contain quotation marks");
                    log.UserError("Output bin filename ({Bin}) must not contain quotation marks", binPath);
                    return false;
                }

                if (effectiveSplitBin && binPath != null)
                    if (!ChdmanTemplateContainsUnescapedTrackVariable(binPath, true))
                    {
                        Console.Error.WriteLine(
                            "A track number variable (%t) must be specified in the output bin filename when --splitbin is enabled");
                        log.UserError(
                            "A track number variable (%t) must be specified in the output bin filename when --splitbin is enabled");
                        return false;
                    }

                if (chd.IsGdRom)
                {
                    // GD-ROM extraction: chdman distinguishes MODE_GDI (isGdiMode) vs
                    // MODE_CUEBIN (Redump CUE/BIN with REMs and has_physical_pregap fixup) vs
                    // MODE_NORMAL (.toc). For GDI we write per-track bins + .gdi (pad-aware, no fixup).
                    // For CUE we write per-track bins with splitframes fixup + Redump CUE with REMs.
                    Directory.CreateDirectory(outputDir);
                    if (isTocMode)
                    {
                        // MODE_NORMAL (.toc) for GD-ROM: generate TOC with DATAFILE entries + single bin
                        var tocPath = outputPath;
                        string binTarget;
                        if (binPath != null)
                        {
                            // chdman variable replacement for %t not applicable to toc single bin, but honor literal
                            // Single-bin toc: expand %t → 1 with printf semantics (CHDSharp convenience, chdman would leave literal)
                            binTarget = binPath.Contains('%', StringComparison.Ordinal)
                                ? ExpandChdmanOutputBinTemplate(binPath, 1, true)
                                : binPath;
                            if (!Path.IsPathRooted(binTarget)) binTarget = Path.Combine(outputDir, binTarget);
                            if (Path.GetExtension(binTarget).Length == 0) binTarget += ".bin";
                        }
                        else
                        {
                            binTarget = Path.Combine(outputDir, baseName + ".bin");
                        }

                        if (File.Exists(tocPath) && !force)
                        {
                            Console.Error.WriteLine($"Error: file already exists ({tocPath})");
                            log.UserError(
                                "Output file already exists: {Path} (use --force to overwrite)",
                                tocPath
                            );
                            return false;
                        }

                        if (File.Exists(binTarget) && !force)
                        {
                            Console.Error.WriteLine($"Error: file already exists ({binTarget})");
                            log.UserError(
                                "Output file already exists: {Path} (use --force to overwrite)",
                                binTarget
                            );
                            return false;
                        }

                        log.Information("Extracting GD-ROM (TOC): {Input} -> {Toc} + {Bin}",
                            Path.GetFileName(inputPath), tocPath, Path.GetFileName(binTarget));
                        var errToc = chd.ExtractToc(tocPath, binTarget);
                        if (errToc != ChdError.Chderrnone)
                        {
                            log.Warning("TOC extraction failed: {Error}", errToc);
                            return false;
                        }

                        log.Information("  Created: {File}", tocPath);
                        log.Information("  Created: {File}", binTarget);
                    }
                    else if (isGdiMode)
                    {
                        // GDI mode: per-track bins + .gdi descriptor.
                        // When --outputbin is supplied, honor %t templating (chdman.cpp:2748).
                        if (binPath != null)
                        {
                            var gdiTrackFiles = new List<string>();
                            var tracks = chd.Tracks!;
                            // GDI always split: default pattern is baseName + "%02t"
                            // but a custom --outputbin template overrides it.
                            for (var ti = 0; ti < tracks.Count; ti++)
                            {
                                var track = tracks[ti];
                                var trackNumber = ti + 1;
                                string trackFileName;
                                string trackFile;
                                // Expand %t template per chdman.cpp:2749 (leading_escape + printf width/sign)
                                if (binPath.Contains('%', StringComparison.Ordinal))
                                {
                                    var expanded =
                                        ExpandChdmanOutputBinTemplate(binPath, trackNumber, true);
                                    trackFile = Path.IsPathRooted(expanded)
                                        ? expanded
                                        : Path.Combine(outputDir, expanded);
                                    var ext = Path.GetExtension(trackFile);
                                    if (ext.Length == 0)
                                        trackFile += track.TrackType == ChdTrackType.Audio ? ".raw" : ".bin";
                                    trackFileName = Path.GetFileName(trackFile);
                                }
                                else
                                {
                                    var ext = track.TrackType == ChdTrackType.Audio ? ".raw" : ".bin";
                                    trackFileName = $"{baseName}{trackNumber:D2}{ext}";
                                    trackFile = Path.Combine(outputDir, trackFileName);
                                }

                                log.Information(
                                    "  Track {Track}: {Frames} frames -> {File}",
                                    trackNumber,
                                    track.Frames,
                                    Path.GetFileName(trackFile)
                                );
                                var trackErr = chd.WriteTrackToFile(track, trackFile, cooked);
                                if (trackErr != ChdError.Chderrnone)
                                {
                                    log.Warning(
                                        "  Track {Track} extraction failed: {Error}",
                                        trackNumber,
                                        trackErr
                                    );
                                    return false;
                                }

                                gdiTrackFiles.Add(trackFileName);
                            }

                            var gdiFile = Path.Combine(outputDir, $"{baseName}.gdi");
                            File.WriteAllText(
                                gdiFile,
                                chd.GenerateGdiDescriptor(gdiTrackFiles.ToArray(), cooked)
                            );
                            log.Information("  Created: {File}", gdiFile);
                            foreach (var f in gdiTrackFiles)
                                log.Information("  Created: {File}", Path.Combine(outputDir, f));
                        }
                        else
                        {
                            log.Information(
                                "Extracting GD-ROM (GDI): {Input} -> {Dir}  ({Mode})",
                                Path.GetFileName(inputPath),
                                outputDir,
                                cooked ? "cooked" : "raw frames"
                            );
                            var created = chd.ExtractToDirectory(outputDir, baseName, cooked: cooked);
                            foreach (var f in created)
                                log.Information("  Created: {File}", f);
                        }
                    }
                    else
                    {
                        // GD-ROM CUE/BIN (Redump) mode: split per-track bins with has_physical_pregap fixup
                        // and a .cue sheet containing REM SINGLE-DENSITY / HIGH-DENSITY AREA.
                        log.Information(
                            "Extracting GD-ROM (CUE split): {Input} -> {Dir}  ({Mode})",
                            Path.GetFileName(inputPath),
                            outputDir,
                            cooked ? "cooked" : "raw frames"
                        );

                        var fixupTracks = chd.GetTracksForCue();
                        var trackNames = new List<string>();
                        for (var ti = 0; ti < fixupTracks.Count; ti++)
                        {
                            var track = fixupTracks[ti];
                            var trackNumber = ti + 1;
                            string trackFileName;
                            string trackFile;
                            if (binPath != null)
                            {
                                var expanded = ExpandChdmanOutputBinTemplate(binPath, trackNumber, true);
                                trackFile = Path.IsPathRooted(expanded)
                                    ? expanded
                                    : Path.Combine(outputDir, expanded);
                                if (Path.GetExtension(trackFile).Length == 0)
                                    trackFile += track.TrackType == ChdTrackType.Audio ? ".raw" : ".bin";
                                trackFileName = Path.GetFileName(trackFile);
                            }
                            else
                            {
                                var ext = track.TrackType == ChdTrackType.Audio ? ".raw" : ".bin";
                                trackFileName = $"{baseName}{trackNumber:D2}{ext}";
                                trackFile = Path.Combine(outputDir, trackFileName);
                            }

                            log.Information(
                                "  Track {Track}: {Frames} frames (pad {Pad} split {Split}) -> {File}",
                                trackNumber,
                                track.Frames,
                                track.PadFrames,
                                track.SplitFrames,
                                Path.GetFileName(trackFile)
                            );

                            ChdError trackErr;
                            if (cooked)
                                trackErr = chd.WriteGdRomTrack(ti, trackFile, true);
                            else
                                trackErr = chd.WriteTrackToFile(chd.Tracks![ti], trackFile, false);

                            if (trackErr != ChdError.Chderrnone)
                            {
                                log.Warning(
                                    "  Track {Track} extraction failed: {Error}",
                                    trackNumber,
                                    trackErr
                                );
                                return false;
                            }

                            trackNames.Add(trackFileName);
                        }

                        var cueFile = Path.Combine(outputDir, $"{baseName}.cue");
                        var cueContent = chd.GenerateGdRomCueSheet(trackNames.ToArray());
                        File.WriteAllText(cueFile, cueContent);
                        log.Information("  Created: {File}", cueFile);
                    }
                }
                else if (effectiveSplitBin && chd is { IsCd: true, Tracks.Count: > 1 })
                {
                    // --splitbin: extract each track to a separate file
                    log.Information(
                        "Extracting CD (split): {Input} -> {Dir}",
                        Path.GetFileName(inputPath),
                        outputDir
                    );
                    Directory.CreateDirectory(outputDir);

                    var trackNames = new List<string>();
                    for (var ti = 0; ti < chd.Tracks.Count; ti++)
                    {
                        var track = chd.Tracks[ti];
                        var trackNumber = ti + 1;
                        string trackFileName;
                        string trackFile;
                        if (binPath != null)
                        {
                            var expanded = ExpandChdmanOutputBinTemplate(binPath, trackNumber, true);
                            trackFile = Path.IsPathRooted(expanded)
                                ? expanded
                                : Path.Combine(outputDir, expanded);
                            // ensure extension: chdman appends .raw for GD-ROM audio, else output_bin_ext
                            if (Path.GetExtension(trackFile).Length == 0)
                                trackFile += isGdiMode && track.TrackType == ChdTrackType.Audio ? ".raw" : ".bin";
                            trackFileName = Path.GetFileName(trackFile);
                        }
                        else
                        {
                            trackFileName = $"track{trackNumber:D2}.bin";
                            trackFile = Path.Combine(outputDir, trackFileName);
                        }

                        log.Information(
                            "  Track {Track}: {Frames} frames -> {File}",
                            trackNumber,
                            track.Frames,
                            Path.GetFileName(trackFile)
                        );
                        var trackErr = chd.WriteTrackToFile(track, trackFile, cooked);
                        if (trackErr != ChdError.Chderrnone)
                        {
                            log.Warning(
                                "  Track {Track} extraction failed: {Error}",
                                trackNumber,
                                trackErr
                            );
                            return false;
                        }

                        trackNames.Add(trackFileName);
                    }

                    // Write CUE sheet referencing per-track files
                    var cueFile = Path.Combine(outputDir, $"{baseName}.cue");
                    var cueSb = new StringBuilder();
                    cueSb.AppendLine("REM Generated by CHDSharp");
                    cueSb.AppendLine(CultureInfo.InvariantCulture, $"REM Tracks: {chd.Tracks.Count}");
                    cueSb.AppendLine();
                    for (var ti = 0; ti < chd.Tracks.Count; ti++)
                    {
                        var track = chd.Tracks[ti];
                        var trackFileName = trackNames[ti];
                        cueSb.AppendLine($"FILE \"{trackFileName}\" BINARY");
                        var modeStr = track.TrackType switch
                        {
                            ChdTrackType.Mode1 or ChdTrackType.Mode1Raw =>
                                $"MODE1/{track.DataSize:D4}",
                            ChdTrackType.Mode2 => $"MODE2/{track.DataSize:D4}",
                            ChdTrackType.Mode2Form1 => $"MODE2/{track.DataSize:D4}",
                            ChdTrackType.Mode2Form2 => $"MODE2/{track.DataSize:D4}",
                            ChdTrackType.Mode2FormMix => $"MODE2/{track.DataSize:D4}",
                            ChdTrackType.Mode2Raw => $"MODE2/{track.DataSize:D4}",
                            ChdTrackType.Audio => "AUDIO",
                            _ => string.Create(
                                CultureInfo.InvariantCulture,
                                $"MODE1/{track.DataSize:D4}"
                            )
                        };
                        cueSb.AppendLine(CultureInfo.InvariantCulture, $"  TRACK {ti + 1:D2} {modeStr}");
                        cueSb.AppendLine("    INDEX 01 00:00:00");
                    }

                    File.WriteAllText(cueFile, cueSb.ToString());
                    log.Information("  Created: {File}", cueFile);
                }
                else if (isTocMode)
                {
                    // MODE_NORMAL (.toc) for CD/non-GD: single bin + .toc descriptor (subcode preserved)
                    var tocPath = outputPath;
                    string binTarget;
                    if (binPath != null)
                    {
                        binTarget = binPath.Contains('%', StringComparison.Ordinal)
                            ? ExpandChdmanOutputBinTemplate(binPath, 1, true)
                            : binPath;
                        if (!Path.IsPathRooted(binTarget)) binTarget = Path.Combine(outputDir, binTarget);
                        if (Path.GetExtension(binTarget).Length == 0) binTarget += ".bin";
                    }
                    else
                    {
                        binTarget = Path.Combine(outputDir, baseName + ".bin");
                    }

                    if (File.Exists(tocPath) && !force)
                    {
                        Console.Error.WriteLine($"Error: file already exists ({tocPath})");
                        log.UserError(
                            "Output file already exists: {Path} (use --force to overwrite)",
                            tocPath
                        );
                        return false;
                    }

                    if (File.Exists(binTarget) && !force)
                    {
                        Console.Error.WriteLine($"Error: file already exists ({binTarget})");
                        log.UserError(
                            "Output file already exists: {Path} (use --force to overwrite)",
                            binTarget
                        );
                        return false;
                    }

                    log.Information("Extracting CD (TOC): {Input} -> {Toc} + {Bin}", Path.GetFileName(inputPath),
                        tocPath, Path.GetFileName(binTarget));
                    var errToc = chd.ExtractToc(tocPath, binTarget);
                    if (errToc != ChdError.Chderrnone)
                    {
                        log.Warning("TOC extraction failed: {Error}", errToc);
                        return false;
                    }

                    log.Information("  Created: {File}", tocPath);
                    log.Information("  Created: {File}", binTarget);
                }
                else
                {
                    // Standard extraction
                    log.Information(
                        "Extracting CD: {Input} -> {Dir}  ({Mode})",
                        Path.GetFileName(inputPath),
                        outputDir,
                        cooked ? "cooked" : "raw frames"
                    );
                    var created = chd.ExtractToDirectory(outputDir, baseName, cooked: cooked);

                    // If --outputbin is specified, rename the BIN file and update the CUE
                    if (binPath != null)
                    {
                        var binFile = created.FirstOrDefault(f =>
                            f.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)
                        );
                        if (binFile != null)
                        {
                            var targetBin = Path.GetFullPath(binPath);
                            if (File.Exists(targetBin) && !force)
                            {
                                log.UserError(
                                    "Output BIN already exists: {Path} (use --force to overwrite)",
                                    targetBin
                                );
                                return false;
                            }

                            File.Move(binFile, targetBin, true);
                            log.Information(
                                "  Renamed: {Old} -> {New}",
                                Path.GetFileName(binFile),
                                targetBin
                            );

                            // Update CUE sheet to reference the new BIN name
                            var cueFile = created.FirstOrDefault(f =>
                                f.EndsWith(".cue", StringComparison.OrdinalIgnoreCase)
                            );
                            if (cueFile != null)
                            {
                                var cueContent = File.ReadAllText(cueFile);
                                var oldBinName = Path.GetFileName(binFile);
                                var newBinName = Path.GetFileName(targetBin);
                                cueContent = cueContent.Replace(oldBinName, newBinName);
                                File.WriteAllText(cueFile, cueContent);
                                log.Information("  Updated CUE: {File}", cueFile);
                            }

                            // Update GDI file to reference the new BIN name
                            var gdiFile = created.FirstOrDefault(f =>
                                f.EndsWith(".gdi", StringComparison.OrdinalIgnoreCase)
                            );
                            if (gdiFile != null)
                            {
                                var gdiContent = File.ReadAllText(gdiFile);
                                var oldBinName = Path.GetFileName(binFile);
                                var newBinName = Path.GetFileName(targetBin);
                                gdiContent = gdiContent.Replace(oldBinName, newBinName);
                                File.WriteAllText(gdiFile, gdiContent);
                                log.Information("  Updated GDI: {File}", gdiFile);
                            }
                        }
                    }

                    foreach (var f in created)
                        log.Information("  Created: {File}", f);
                }
            }
        }
        catch (Exception ex)
            when (ex
                      is IOException
                          or UnauthorizedAccessException
                          or InvalidDataException
                          or ArgumentException
                 )
        {
            log.Warning("extractcd failed: {Message}", ex.Message);
            return false;
        }

        return true;
    }

    /// <summary>Pauses before exit when the application was launched by double-clicking (no arguments).</summary>
    private static void WaitForExitIfDoubleClicked()
    {
        // When launched by double-click, Environment.GetCommandLineArgs() has exactly 1 entry
        // and stdin is not redirected. In that case, pause so the user can read the output.
        if (Interlocked.Exchange(ref _exitPrompted, 1) == 1)
            return;

        if (Environment.GetCommandLineArgs().Length <= 1 && !Console.IsInputRedirected)
        {
            Console.WriteLine();
            Console.Write("Press any key to exit...");
            try
            {
                Console.ReadKey(true);
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "Console read for exit prompt failed (no console available)");
            }
        }
    }

    [GeneratedRegex("(?<lead>%*)(?<spec>%(?<part>[+-]?\\d+)?(?<type>[a-zA-Z]))", RegexOptions.Compiled, 1000)]
    private static partial Regex MyRegex();

    /// <summary>
    ///     Mirrors chdman's console behaviour while encoding (chdman.cpp:967 progress and
    ///     chdman.cpp:1520 completion): writes a throttled (0.5 s) progress line to stderr and a
    ///     final "Compression complete ... final ratio" line. In verbose mode the line is one
    ///     entry per hunk (codec, sizes, ratio) plus a Serilog summary; otherwise it is the
    ///     chdman-style percentage line so redirected consumers (line-based readers treat a
    ///     lone CR as a line terminator) and TTY users see the same live output chdman gives.
    /// </summary>
    private sealed class EncodeProgressLogger
    {
        private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
        private readonly long _intervalTicks = Stopwatch.Frequency / 2; // 0.5s like chdman.cpp:967
        private readonly bool _verbose;
        private long _lastTicks;
        private long _totalRaw;
        private long _totalStored;

        public EncodeProgressLogger(bool verbose)
        {
            _verbose = verbose;
            Options.HunkCompleted = p =>
            {
                _totalRaw += p.RawBytes;
                _totalStored += p.StoredBytes;
                _counts[p.CodecName] = _counts.GetValueOrDefault(p.CodecName) + 1;
                var now = Stopwatch.GetTimestamp();
                var isLast = p.HunkIndex + 1 >= p.HunkCount;
                if (!isLast && _lastTicks != 0 && now - _lastTicks < _intervalTicks)
                    return;
                _lastTicks = now;

                if (_verbose)
                {
                    // chdman progress goes to stderr; also log via Serilog for consistency
                    Console.Error.Write(
                        $"  hunk {p.HunkIndex,6}/{p.HunkCount,6}  {p.CodecName,-5} {p.RawBytes,10} -> {p.StoredBytes,10} B  ({p.Ratio,5:P1})\r");
                    if (isLast)
                        Console.Error.WriteLine();
                    Log.Logger.Information(
                        "  hunk {Hunk,6}/{Count,6}  {Codec,-5} {Raw,10} -> {Stored,10} B  ({Ratio,5:P1})",
                        p.HunkIndex,
                        p.HunkCount,
                        p.CodecName,
                        p.RawBytes,
                        p.StoredBytes,
                        p.Ratio
                    );
                }
                else
                {
                    // chdman.cpp:1513 / chdman.cpp:1520 formats, throttled the same way
                    var ratioPercent = _totalRaw == 0 ? 100.0 : 100.0 * _totalStored / _totalRaw;
                    if (isLast)
                        Console.Error.Write(
                            FormattableString.Invariant(
                                $"Compression complete ... final ratio = {ratioPercent:F1}%            \n"));
                    else
                        Console.Error.Write(
                            FormattableString.Invariant(
                                $"Compressing, {100.0 * (p.HunkIndex + 1) / p.HunkCount:F1}% complete... (ratio={ratioPercent:F1}%)  \r"));
                }
            };
        }

        /// <summary>The <see cref="ChdEncodeOptions" /> to pass to the encoder.</summary>
        public ChdEncodeOptions Options { get; } = new();

        public void LogSummary()
        {
            if (!_verbose)
                return;

            var overall = _totalRaw == 0 ? 1.0 : _totalStored / (double)_totalRaw;
            Log.Logger.Information(
                "  Ratio: {Stored:N0} / {Raw:N0} bytes = {Overall:P1}  [{Counts}]",
                _totalStored,
                _totalRaw,
                overall,
                string.Join(
                    ", ",
                    _counts
                        .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                        .Select(kv => $"{kv.Key}: {kv.Value}")
                )
            );
        }
    }
}