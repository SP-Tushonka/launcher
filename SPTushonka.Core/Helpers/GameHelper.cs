using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using SPTarkov.Core.Configuration;
using SPTarkov.Core.Patching;
using SPTarkov.Core.SPT;
using SPTarkov.Core.SPT.Bundles;
using SPTarkov.Core.SPT.Responses;
using Version = SemanticVersioning.Version;

namespace SPTarkov.Core.Helpers;

public class GameHelper
{
    private const string LoaderProductName = "Single Player Tushonka";
    private const string SmartAppControlKey = @"SYSTEM\CurrentControlSet\Control\CI\Policy";
    private const string SmartAppControlValue = "VerifiedAndReputablePolicyState";
    private const int SmartAppControlEnforced = 1;
    private const string CodeIntegrityLog = "Microsoft-Windows-CodeIntegrity/Operational";
    private const int CodeIntegrityBlockEvent = 3077;
    private const int CodeIntegrityEventsToRead = 50;
    private const string DefenderLog = "Microsoft-Windows-Windows Defender/Operational";
    private const int DefenderActionEvent = 1117;
    private const int DefenderEventsToRead = 200;
    private const string DefenderFilePrefix = "file:_";

    private readonly ConfigHelper _configHelper;
    private readonly ILogger<GameHelper> _logger;
    private readonly StateHelper _stateHelper;
    private readonly HttpHelper _httpHelper;
    private readonly FilePatcher _filePatcher;
    private readonly LocaleHelper _localeHelper;
    private readonly LinuxHelper _linuxHelper;
    private readonly BundleHelper _bundleHelper;

    public string? ErrorMessage;

    private Process? _umu;
    private DateTime _launchedAt;

    /// <summary>
    ///     Whether the next start still has to set up the Wine prefix, which can take minutes
    /// </summary>
    public bool NeedsPrefixSetup
    {
        get
        {
            return OperatingSystem.IsLinux() && !File.Exists(Path.Join(_configHelper.GetConfig().LinuxSettings.PrefixPath, "system.reg"));
        }
    }

    private List<string> Patches
    {
        get { return Directory.GetDirectories(Paths.PatchPath).ToList(); }
    }

    public GameHelper(
        StateHelper stateHelper,
        ILogger<GameHelper> logger,
        ConfigHelper configHelper,
        FilePatcher filePatcher,
        HttpHelper httpHelper,
        LocaleHelper localeHelper,
        LinuxHelper linuxHelper,
        BundleHelper bundleHelper
    )
    {
        _bundleHelper = bundleHelper;
        _stateHelper = stateHelper;
        _logger = logger;
        _configHelper = configHelper;
        _filePatcher = filePatcher;
        _httpHelper = httpHelper;
        _localeHelper = localeHelper;
        _linuxHelper = linuxHelper;
    }

    public async Task<bool> CheckGame()
    {
        if (await IsCoreDllVersionMismatched())
        {
            return false;
        }

        _logger.LogInformation("Core dll matches");

        SetupGameFiles();

        return true;
    }

    public async Task<bool> PatchGame()
    {
        PatchResultInfo? lastResult = null;
        try
        {
            await foreach (var result in PatchFiles())
            {
                lastResult = result;
            }
        }
        catch (Exception e)
        {
            _logger.LogError("patching failed: {e}", e);
            ErrorMessage = _localeHelper.Get("game_helper_error_4");
            return false;
        }

        // The client cannot start on game files that were left unpatched
        if (lastResult != null && !lastResult.Ok)
        {
            _logger.LogError("patching failed: {status}", lastResult.Status);
            ErrorMessage = _localeHelper.Get("game_helper_error_4");

            if (lastResult.Status == PatchResultEnum.InputLengthMismatch)
            {
                var expected = await GetCompatibleGameVersion();
                var installed = GetInstalledGameVersion(Path.Join(_configHelper.GetGamePath(), "EscapeFromTarkov.exe"), expected);
                if (installed == expected && installed != "unknown" && lastResult.File != null)
                {
                    // The game version is right, so the one file that does not fit was replaced or left over from another version
                    var file = Path.GetRelativePath(_configHelper.GetGamePath(), lastResult.File);
                    _logger.LogError("{file} does not belong to game version {installed}", file, installed);
                    ErrorMessage = string.Format(_localeHelper.Get("game_helper_error_11"), file, installed);
                }
                else
                {
                    _logger.LogError("Game version {installed} is installed but this SPT build needs {expected}", installed, expected);
                    ErrorMessage = string.Format(_localeHelper.Get("game_helper_error_10"), installed, expected);
                }
            }

            if (lastResult.Status == PatchResultEnum.AccessDenied && lastResult.File != null)
            {
                var file = Path.GetRelativePath(_configHelper.GetGamePath(), lastResult.File);
                _logger.LogError("{file} could not be written", file);
                ErrorMessage = string.Format(_localeHelper.Get("game_helper_error_14"), file);
            }

            return false;
        }

        return true;
    }

    private static string GetInstalledGameVersion(string clientExecutable, string expected)
    {
        if (!File.Exists(clientExecutable))
        {
            return "unknown";
        }

        // Servers name a build either as 1.3.5.1.48982 or as 0.16.9.40743. The installed one is shown the same way so the two compare
        var info = FileVersionInfo.GetVersionInfo(clientExecutable);
        var parts = info.ProductVersion?.Split('-');
        if (parts != null && parts.Length >= 2 && expected.Count(c => c == '.') != 3)
        {
            return $"{parts[0]}.{parts[1]}";
        }

        return string.IsNullOrEmpty(info.FileVersion) ? "unknown" : info.FileVersion;
    }

    private async Task<string> GetCompatibleGameVersion()
    {
        try
        {
            var call = await _httpHelper.GameServerGet<SPTVersionResponse>(Urls.EftVersion, CancellationToken.None);
            if (!string.IsNullOrEmpty(call?.Response))
            {
                return call.Response;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError("Could not get the game version from the server: {ex}", ex);
        }

        return "unknown";
    }

    /// <summary>
    /// Fetches and verifies mod bundles so the client finds them already in place
    /// </summary>
    public async Task<bool> AcquireBundles(IProgress<BundleProgress>? progress, CancellationToken token)
    {
        if (await _bundleHelper.AcquireBundlesAsync(progress, token))
        {
            return true;
        }

        ErrorMessage = _bundleHelper.ErrorMessage ?? _localeHelper.Get("game_helper_error_9");
        return false;
    }

    public bool LaunchGame()
    {
        ErrorMessage = null;
        _logger.LogInformation("Launching game");
        _logger.LogInformation("account name: {acc}", _stateHelper.SelectedProfile?.Username);
        _logger.LogInformation("Server: {server}", _stateHelper.SelectedServer?.IpAddress);

        // check game path
        var clientExecutable = Path.Join(_configHelper.GetGamePath(), "EscapeFromTarkov.exe");

        if (!File.Exists(clientExecutable))
        {
            _logger.LogError("Could not find {ClientExecutable}", clientExecutable);
            ErrorMessage = _localeHelper.Get("game_helper_error_5");
            return false;
        }

        _logger.LogInformation("Valid game path: {ClientExecutable}", clientExecutable);

        if (!LoaderIsInstalled() || SmartAppControlIsOn())
        {
            return false;
        }

        _launchedAt = DateTime.UtcNow;

        bool success =
            OperatingSystem.IsWindows() ? LaunchGameWindows(clientExecutable)
            : OperatingSystem.IsLinux() ? LaunchGameLinux(clientExecutable)
            : false;

        if (!success)
        {
            return false;
        }

        return true;
    }

    // Without the loader the client reaches BSG's BattlEye check and quits over a service the player never installed
    private bool LoaderIsInstalled()
    {
        var loader = Path.Join(_configHelper.GetGamePath(), "version.dll");
        if (!File.Exists(loader))
        {
            _logger.LogError("Could not find {loader}", loader);
            ErrorMessage = RemovedByDefender() ?? _localeHelper.Get("game_helper_error_12");
            return false;
        }

        var product = GetProductName(loader);
        if (product != LoaderProductName)
        {
            _logger.LogError("{loader} belongs to {product} and is not the SPT loader", loader, product);
            ErrorMessage = _localeHelper.Get("game_helper_error_13");
            return false;
        }

        _logger.LogInformation("Loader found: {loader}", loader);
        return true;
    }

    private static string? GetProductName(string file)
    {
        if (OperatingSystem.IsWindows())
        {
            return FileVersionInfo.GetVersionInfo(file).ProductName;
        }

        // FileVersionInfo only reads .NET files outside Windows
        try
        {
            using PEReader reader = new(File.OpenRead(file));
            var resources = reader.GetSectionData(".rsrc").GetContent().AsSpan();
            var key = MemoryMarshal.AsBytes("ProductName\0".AsSpan());
            var keyStart = resources.IndexOf(key);
            if (keyStart < 0)
            {
                return null;
            }

            var value = MemoryMarshal.Cast<byte, char>(resources[(keyStart + key.Length)..]).TrimStart('\0');
            var valueEnd = value.IndexOf('\0');
            return valueEnd < 0 ? null : value[..valueEnd].ToString();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return null;
        }
    }

    // Smart App Control refuses unsigned files as they load, and the client dies without showing anything
    private bool SmartAppControlIsOn()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        using var policy = Registry.LocalMachine.OpenSubKey(SmartAppControlKey);
        if (policy?.GetValue(SmartAppControlValue) is not int state || state != SmartAppControlEnforced)
        {
            return false;
        }

        _logger.LogError("Smart App Control is on and will block the client");
        ErrorMessage = _localeHelper.Get("game_helper_error_15");
        return true;
    }

    private bool LaunchGameWindows(string clientExecutable)
    {
        // Start game
        var args =
            $"-force-gfx-jobs native -token={_stateHelper.SelectedProfile?.ProfileId} -config="
            + $"{{'BackendUrl':'https://{_stateHelper.SelectedServer?.IpAddress}','Version':'live','MatchingVersion':'live'}}";

        _logger.LogInformation("args: {Args}", args);

        var clientProcess = new ProcessStartInfo(clientExecutable)
        {
            Arguments = args,
            UseShellExecute = false,
            WorkingDirectory = _configHelper.GetGamePath(),
        };

        try
        {
            Process.Start(clientProcess);
            _logger.LogInformation("Game process started");
        }
        catch (Exception ex)
        {
            _logger.LogError($"Starting game process failed: {ex}");
            ErrorMessage = _localeHelper.Get("game_helper_error_6");
            return false;
        }

        return true;
    }

    private bool LaunchGameLinux(string clientExecutable)
    {
        List<string> argsList =
        [
            "-force-gfx-jobs",
            "native",
            $"-token={_stateHelper.SelectedProfile?.ProfileId}",
            $"-config={{'BackendUrl':'https://{_stateHelper.SelectedServer?.IpAddress}','Version':'live','MatchingVersion':'live'}}",
        ];

        _logger.LogInformation("args: {Args}", string.Join(" ", argsList));

        _umu = _linuxHelper.RunInPrefix(clientExecutable, argsList);
        if (_umu is null)
        {
            ErrorMessage = _localeHelper.Get("game_helper_error_6");
            return false;
        }

        return true;
    }

    private async IAsyncEnumerable<PatchResultInfo> PatchFiles()
    {
        await foreach (var info in TryPatchFiles(false))
        {
            yield return info;

            if (info.Ok)
            {
                continue;
            }

            // This will run _after_ the caller decides to continue iterating.
            await foreach (var secondInfo in TryPatchFiles(true))
            {
                yield return secondInfo;
            }

            yield break;
        }
    }

    private async IAsyncEnumerable<PatchResultInfo> TryPatchFiles(bool ignoreInputHashMismatch)
    {
        var gamePath = _configHelper.GetGamePath();
        var patched = Patches
            .SelectMany(patch => _filePatcher.Targets(gamePath, patch))
            .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        _filePatcher.Restore(gamePath, patched);

        var processed = 0;
        var countpatches = Patches.Count;

        foreach (var patch in Patches)
        {
            var result = await _filePatcher.Run(gamePath, patch, ignoreInputHashMismatch);
            if (!result.Ok)
            {
                yield return new PatchResultInfo(result.Status, processed, countpatches) { File = result.File };
                yield break;
            }

            processed++;
            var ourResult = new PatchResultInfo(PatchResultEnum.Success, processed, countpatches);
            yield return ourResult;
        }
    }

    private async Task<bool> IsCoreDllVersionMismatched()
    {
        try
        {
            var call = await _httpHelper.GameServerGet<SPTVersionResponse>(Urls.Version, CancellationToken.None);

            // Server returns "X.Y.Z" (release) or "X.Y.Z - <bleeding edge text>" (dev build); take the numeric core.
            var serverVersion = new Version(call?.Response!.Split('-')[0].Trim());
            var coreDllPath = Path.Join(_configHelper.GetGamePath(), Paths.CoreDllPath);
            if (!File.Exists(coreDllPath))
            {
                _logger.LogError("Core dll missing: {coreDllPath}", coreDllPath);
            }

            // Read the DLL's numeric parts directly; its FileVersion may carry a 4th (revision) segment that SemVer rejects.
            var coreDllVersionInfo = FileVersionInfo.GetVersionInfo(coreDllPath);
            var dllVersion = new Version(
                coreDllVersionInfo.FileMajorPart,
                coreDllVersionInfo.FileMinorPart,
                coreDllVersionInfo.FileBuildPart
            );

            _logger.LogInformation("server version: {serverVersion} - core dll version: {DllVersion}", serverVersion, dllVersion);

            // Edge case, running on locally built modules dlls, ignore check and return ok
            if (
                dllVersion.Major != 1
                && serverVersion.Major == dllVersion.Major
                && serverVersion.Minor == dllVersion.Minor
                && serverVersion.Patch == dllVersion.Patch
            )
            {
                return false; // Versions match, hooray
            }

            _logger.LogError("Core dll mismatch");
            ErrorMessage = _localeHelper.Get("game_helper_error_2");
            return false;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError("Connection lost/refused: {ex}", ex);
            ErrorMessage = _localeHelper.Get("game_helper_error_7");
        }
        catch (Exception ex)
        {
            _logger.LogError("Exception occured: {ex}", ex);
            ErrorMessage = _localeHelper.Get("game_helper_error_8");
        }

        return true;
    }

    private void SetupGameFiles()
    {
        var files = new[]
        {
            GetFileForCleanup("BattlEye"),
            GetFileForCleanup("Logs"),
            GetFileForCleanup("ConsistencyInfo"),
            GetFileForCleanup("EscapeFromTarkov_BE.exe"),
            GetFileForCleanup("Uninstall.exe"),
            GetFileForCleanup("UnityCrashHandler64.exe"),
            GetFileForCleanup("WinPixEventRuntime.dll"),
            // Don't allow excluding this from cleanup ever
            Path.Join(_configHelper.GetGamePath(), Paths.HwechoDllPath),
        };

        foreach (var file in files)
        {
            if (file == null)
            {
                continue;
            }

            if (Directory.Exists(file))
            {
                TryRemoveFilesRecursively(new DirectoryInfo(file));
            }

            if (File.Exists(file))
            {
                _logger.LogInformation("Deleting file: {file}", file);
                File.Delete(file);
            }
        }
    }

    private string? GetFileForCleanup(string fileName)
    {
        if (_configHelper.GetConfig().ExcludeFromCleanup.Contains(fileName))
        {
            _logger.LogInformation("Excluded {fileName} from file cleanup", fileName);
            return null;
        }

        return Path.Join(_configHelper.GetGamePath(), fileName);
    }

    private bool TryRemoveFilesRecursively(DirectoryInfo basedir)
    {
        _logger.LogInformation("Recursive Removal: {DirectoryInfo}", basedir);

        if (!basedir.Exists)
        {
            return true;
        }

        try
        {
            // remove subdirectories
            foreach (var dir in basedir.EnumerateDirectories())
            {
                TryRemoveFilesRecursively(dir);
            }

            // remove files
            var files = basedir.GetFiles();

            foreach (var file in files)
            {
                file.IsReadOnly = false;
                file.Delete();
            }

            // remove directory
            basedir.Delete();
        }
        catch (Exception ex)
        {
            _logger.LogError("Exception occured in removing files: {ex}", ex);
            return false;
        }

        return true;
    }

    private static string GameProcessName
    {
        get { return OperatingSystem.IsWindows() ? "EscapeFromTarkov" : "EscapeFromTarko"; }
    }

    public async Task<bool> WaitForGameRunning(TimeSpan timeout, CancellationToken token)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline)
        {
            var processes = Process.GetProcessesByName(GameProcessName);

            try
            {
                if (processes.Length > 0)
                {
                    return true;
                }
            }
            finally
            {
                foreach (var process in processes)
                {
                    process.Dispose();
                }
            }

            if (_umu is not null && _umu.HasExited)
            {
                _logger.LogError("umu-run exited with code {ExitCode} before the game started", _umu.ExitCode);
                ErrorMessage = _localeHelper.Get("game_helper_error_6");
                return false;
            }

            await Task.Delay(1000, token);
        }

        _logger.LogWarning("Game process did not appear within {Timeout}", timeout);
        ErrorMessage = _localeHelper.Get("game_helper_error_6");
        return false;
    }

    public async Task<bool> MonitorGame()
    {
        // Proton can take some time to launch the game, so we'll delay a bit
        await Task.Delay(12000);
        using var process = Process.GetProcessesByName(GameProcessName).FirstOrDefault();

        if (process == null)
        {
            _logger.LogWarning("Game process was not running 12 seconds after launch");
            ReportStartupFailure();
            return false;
        }

        DateTime? startTime = null;
        try
        {
            // Holding a handle keeps the exit code readable once the process is gone.
            _ = process.SafeHandle;
            startTime = process.StartTime;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not open game process: {Message}", ex.Message);
        }

        while (!process.HasExited)
        {
            await Task.Delay(3000);
        }

        var uptime = startTime is null ? "unknown" : (DateTime.Now - startTime.Value).ToString(@"hh\:mm\:ss");
        try
        {
            _logger.LogInformation("Game exited with code 0x{ExitCode:X8} after {Uptime}", process.ExitCode, uptime);
        }
        catch (InvalidOperationException)
        {
            _logger.LogInformation("Game exited with unknown code after {Uptime}", uptime);
        }

        ReportStartupFailure();
        return false;
    }

    // A client that stops before it is playable leaves nothing on screen, so the logs have to say how far it got
    private void ReportStartupFailure()
    {
        var gamePath = _configHelper.GetGamePath();

        // BepInEx only writes once the loader, the metadata and the runtime are all up
        if (WrittenSinceLaunch(Path.Join(gamePath, "BepInEx", "LogOutput.log")))
        {
            return;
        }

        // The loader writes its log before Unity reaches anything, so an older one means it never ran
        if (!WrittenSinceLaunch(Path.Join(gamePath, "tushonka.log")))
        {
            _logger.LogError("The loader did not run, its log was not written");
            ErrorMessage = RemovedByDefender() ?? _localeHelper.Get("game_helper_error_16");
            return;
        }

        var blocked = BlockedByCodeIntegrity();
        if (blocked != null)
        {
            _logger.LogError("Code Integrity blocked {file}", blocked);
            ErrorMessage = string.Format(_localeHelper.Get("game_helper_error_17"), blocked);
        }
    }

    private bool WrittenSinceLaunch(string path)
    {
        return File.Exists(path) && File.GetLastWriteTimeUtc(path) >= _launchedAt;
    }

    // Windows records the file it refused to load, which is the only place that name appears
    private string? BlockedByCodeIntegrity()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            EventLogQuery query = new(CodeIntegrityLog, PathType.LogName, $"*[System[EventID={CodeIntegrityBlockEvent}]]")
            {
                ReverseDirection = true,
            };

            using EventLogReader reader = new(query);
            for (var read = 0; read < CodeIntegrityEventsToRead; read++)
            {
                using var record = reader.ReadEvent();
                if (record == null || record.TimeCreated < _launchedAt.ToLocalTime())
                {
                    return null;
                }

                var xml = record.ToXml();
                var process = EventData(xml, "Process Name");
                if (process == null || !process.EndsWith($"{GameProcessName}.exe", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var file = EventData(xml, "File Name");
                if (file != null)
                {
                    return Path.GetFileName(file);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not read {log}: {message}", CodeIntegrityLog, ex.Message);
        }

        return null;
    }

    // Defender names the file it took and what it called a threat, which beats asking the player to go looking
    private string? RemovedByDefender()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var gamePath = _configHelper.GetGamePath();

        try
        {
            EventLogQuery query = new(DefenderLog, PathType.LogName, $"*[System[EventID={DefenderActionEvent}]]")
            {
                ReverseDirection = true,
            };

            using EventLogReader reader = new(query);
            for (var read = 0; read < DefenderEventsToRead; read++)
            {
                using var record = reader.ReadEvent();
                if (record == null)
                {
                    return null;
                }

                var xml = record.ToXml();
                var action = EventData(xml, "Action Name");
                if (action != "Quarantine" && action != "Remove")
                {
                    continue;
                }

                // A detection that is not about a file holds a command line or a registry key instead of a path
                var path = EventData(xml, "Path");
                if (path == null || !path.StartsWith(DefenderFilePrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                path = path[DefenderFilePrefix.Length..];
                if (!path.StartsWith(gamePath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var threat = EventData(xml, "Threat Name") ?? "a threat";
                _logger.LogError("Defender took {file} as {threat}", path, threat);
                return string.Format(_localeHelper.Get("game_helper_error_18"), Path.GetFileName(path), threat);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not read {log}: {message}", DefenderLog, ex.Message);
        }

        return null;
    }

    private static string? EventData(string xml, string name)
    {
        var match = Regex.Match(xml, $"<Data Name='{name}'>([^<]*)</Data>");
        return match.Success ? match.Groups[1].Value : null;
    }
}
