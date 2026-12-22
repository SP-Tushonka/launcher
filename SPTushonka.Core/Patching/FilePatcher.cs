/* FilePatcher.cs
 * License: NCSA Open Source License
 *
 * Copyright: SPT
 * AUTHORS:
 * waffle.lord
 */

using Microsoft.Extensions.Logging;
using SharpHDiffPatch.Core;

namespace SPTarkov.Core.Patching;

public class FilePatcher(ILogger<FilePatcher> logger)
{
    private PatchResultInfo Patch(string targetfile, string patchfile, bool ignoreInputHashMismatch = false)
    {
        var backupFile = $"{targetfile}.spt-bak";

        try
        {
            // A game update copied over the install leaves the previous build's backup next to the new original
            var expectedSize = HDiffPatch.GetHDiffOldSize(patchfile);
            if (
                File.Exists(backupFile)
                && new FileInfo(backupFile).Length != expectedSize
                && new FileInfo(targetfile).Length == expectedSize
            )
            {
                logger.LogWarning("{backup} is from another game version, replacing it with the current {file}", backupFile, targetfile);
                File.Copy(targetfile, backupFile, true);
            }

            // Backup the original file if a backup doesn't exist yet
            if (!File.Exists(backupFile))
            {
                File.Copy(targetfile, backupFile);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            logger.LogError("could not back up {file}: {ex}", targetfile, ex);
            return new PatchResultInfo(PatchResultEnum.AccessDenied, 1, 1) { File = targetfile };
        }

        var result = ApplyPatch(patchfile, backupFile, targetfile);
        if (result.Status == PatchResultEnum.InputChecksumMismatch && ignoreInputHashMismatch)
        {
            return new PatchResultInfo(PatchResultEnum.Success, 1, 1);
        }

        return result;
    }

    /// <summary>
    ///     Get the game files a patch folder changes
    /// </summary>
    /// <param name="targetpath">Game folder</param>
    /// <param name="patchpath">Patch folder holding the deltas</param>
    /// <returns>Full paths of the game files the deltas patch</returns>
    public IEnumerable<string> Targets(string targetpath, string patchpath)
    {
        return DeltaFiles(patchpath).Select(file => TargetOf(targetpath, patchpath, file));
    }

    // get all patch files within patchpath and it's sub directories.
    private static FileInfo[] DeltaFiles(string patchpath)
    {
        return new DirectoryInfo(patchpath).GetFiles("*.delta", SearchOption.AllDirectories);
    }

    private static string TargetOf(string targetpath, string patchpath, FileInfo delta)
    {
        // get the relative portion of the patch file that will be appended to target path in order to create an official target file.
        var relativefile = delta.FullName.Substring(patchpath.Length).TrimStart('\\', '/');

        // create a target file from the relative patch file while utilizing target path as the root directory.
        return Path.GetFullPath(Path.Join(targetpath, relativefile.Replace(".delta", "")));
    }

    private PatchResultInfo PatchAll(string targetpath, string patchpath, bool ignoreInputHashMismatch = false)
    {
        var patchfiles = DeltaFiles(patchpath);

        var countfiles = patchfiles.Length;

        var processed = 0;

        foreach (var file in patchfiles)
        {
            var result = Patch(TargetOf(targetpath, patchpath, file), file.FullName, ignoreInputHashMismatch);

            if (!result.Ok)
            {
                // patch failed
                return result;
            }

            processed++;
        }

        return new PatchResultInfo(PatchResultEnum.Success, processed, countfiles);
    }

    public async Task<PatchResultInfo> Run(string targetPath, string patchPath, bool ignoreInputHashMismatch = false)
    {
        return PatchAll(targetPath, patchPath, ignoreInputHashMismatch);
    }

    /// <summary>
    ///     Put every backed up game file back
    /// </summary>
    /// <param name="filepath">Game folder</param>
    /// <param name="skip">Full paths of game files to leave alone, because patching rebuilds them from their backup anyway</param>
    public void Restore(string filepath, IReadOnlySet<string>? skip = null)
    {
        RestoreRecurse(new DirectoryInfo(filepath), skip ?? new HashSet<string>());
    }

    private void RestoreRecurse(DirectoryInfo basedir, IReadOnlySet<string> skip)
    {
        IEnumerable<DirectoryInfo> subdirectories;
        if (OperatingSystem.IsLinux())
        {
            // We skip symbolic links and junction points to avoid going beyond the game’s catalog limits.
            if ((basedir.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return;
            }

            // scan subdirectories without reparse points
            subdirectories = basedir.EnumerateDirectories("*", new EnumerationOptions { RecurseSubdirectories = false });
        }
        else
        {
            subdirectories = basedir.EnumerateDirectories();
        }

        // scan subdirectories
        foreach (var dir in subdirectories)
        {
            RestoreRecurse(dir, skip);
        }

        // scan files
        var files = basedir.GetFiles();

        foreach (var file in files)
        {
            if (file.Extension == ".spt-bak")
            {
                var target = Path.ChangeExtension(file.FullName, null);

                // A backup from before a game update would overwrite the new game file and break patching for good
                if (skip.Contains(target))
                {
                    continue;
                }

                // remove patched file
                try
                {
                    var patched = new FileInfo(target);
                    patched.IsReadOnly = false;
                    patched.Delete();

                    // Restore from backup
                    File.Copy(file.FullName, target);
                }
                catch (Exception ex)
                {
                    logger.LogError("exception thrown: {ex}", ex);
                }
            }
        }
    }

    private PatchResultInfo ApplyPatch(string patchFilePath, string sourceFilePath, string targetFilePath)
    {
        // A game file from another client version cannot be patched, and trying would leave it truncated
        var expectedSize = HDiffPatch.GetHDiffOldSize(patchFilePath);
        var actualSize = new FileInfo(sourceFilePath).Length;
        if (actualSize != expectedSize)
        {
            logger.LogError("{file} is {actual} bytes but the patch expects {expected}", targetFilePath, actualSize, expectedSize);
            return new PatchResultInfo(PatchResultEnum.InputLengthMismatch, 1, 1) { File = targetFilePath };
        }

        // Patch into a temporary file so a failed patch leaves the game file as it was
        var tempFile = $"{targetFilePath}.spt-tmp";
        try
        {
            var patcher = new HDiffPatch();
            HDiffPatch.LogVerbosity = Verbosity.Quiet;

            patcher.Initialize(patchFilePath);
            patcher.Patch(sourceFilePath, tempFile, false);
            File.Move(tempFile, targetFilePath, true);
        }
        catch (Exception ex)
        {
            logger.LogError("exception thrown: {ex}", ex);
            var refused = ex is UnauthorizedAccessException or IOException;
            DiscardTemporaryFile(tempFile);
            if (refused)
            {
                return new PatchResultInfo(PatchResultEnum.AccessDenied, 1, 1) { File = targetFilePath };
            }

            return new PatchResultInfo(PatchResultEnum.OutputChecksumMismatch, 1, 1);
        }

        return new PatchResultInfo(PatchResultEnum.Success, 1, 1);
    }

    private void DiscardTemporaryFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex)
        {
            // Leaving the file behind keeps the failure that got us here as the one reported
            logger.LogWarning("could not remove {file}: {ex}", path, ex);
        }
    }
}
