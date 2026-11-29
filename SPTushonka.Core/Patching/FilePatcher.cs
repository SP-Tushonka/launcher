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
        // Backup the original file if a backup doesn't exist yet
        var backupFile = $"{targetfile}.spt-bak";
        if (!File.Exists(backupFile))
        {
            File.Copy(targetfile, backupFile);
        }

        var result = ApplyPatch(patchfile, backupFile, targetfile);
        if (result.Status == PatchResultEnum.InputChecksumMismatch && ignoreInputHashMismatch)
        {
            return new PatchResultInfo(PatchResultEnum.Success, 1, 1);
        }

        return result;
    }

    private PatchResultInfo PatchAll(string targetpath, string patchpath, bool ignoreInputHashMismatch = false)
    {
        var di = new DirectoryInfo(patchpath);

        // get all patch files within patchpath and it's sub directories.
        var patchfiles = di.GetFiles("*.delta", SearchOption.AllDirectories);

        var countfiles = patchfiles.Length;

        var processed = 0;

        foreach (FileInfo file in patchfiles)
        {
            FileInfo target;

            // get the relative portion of the patch file that will be appended to target path in order to create an official target file.
            var relativefile = file.FullName.Substring(patchpath.Length).TrimStart('\\', '/');

            // create a target file from the relative patch file while utilizing target path as the root directory.
            target = new FileInfo(Path.Join(targetpath, relativefile.Replace(".delta", "")));

            var result = Patch(target.FullName, file.FullName, ignoreInputHashMismatch);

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

    public void Restore(string filepath)
    {
        RestoreRecurse(new DirectoryInfo(filepath));
    }

    private void RestoreRecurse(DirectoryInfo basedir)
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
            subdirectories = basedir.EnumerateDirectories(
                "*",
                new EnumerationOptions
                {
                    RecurseSubdirectories = false
                }
            );
        }
        else
        {
            subdirectories = basedir.EnumerateDirectories();
        }

        // scan subdirectories
        foreach (var dir in subdirectories)
        {
            RestoreRecurse(dir);
        }

        // scan files
        var files = basedir.GetFiles();

        foreach (var file in files)
        {
            if (file.Extension == ".spt-bak")
            {
                var target = Path.ChangeExtension(file.FullName, null);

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
            logger.LogError(
                "{file} is {actual} bytes but the patch expects {expected}",
                targetFilePath,
                actualSize,
                expectedSize
            );
            return new PatchResultInfo(PatchResultEnum.InputLengthMismatch, 1, 1);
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
            File.Delete(tempFile);
            return new PatchResultInfo(PatchResultEnum.OutputChecksumMismatch, 1, 1);
        }

        return new PatchResultInfo(PatchResultEnum.Success, 1, 1);
    }
}
