using System.IO;

namespace Chassis_Master_Test_Suite.Session;

public enum OfflineFileRenameStatus
{
    Success,
    Unchanged,
    InvalidName,
    Conflict,
    NotFound,
    IoFailure
}

public readonly record struct OfflineFileRenameResult(
    OfflineFileRenameStatus Status,
    string DisplayName,
    string FilePath,
    string? PreviousFilePath = null,
    string? ErrorDetail = null)
{
    public bool Accepted => Status is OfflineFileRenameStatus.Success or OfflineFileRenameStatus.Unchanged;
}

public static class OfflineFileRename
{
    public const string DefaultExtension = ".vbo";

    private static readonly HashSet<string> ReservedStems = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string PreferredExtension(OfflineFileEntry entry)
    {
        var fromPath = Path.GetExtension(entry.FilePath);
        if (!string.IsNullOrEmpty(fromPath))
            return fromPath;
        var fromName = Path.GetExtension(entry.DisplayName);
        return string.IsNullOrEmpty(fromName) ? DefaultExtension : fromName;
    }

    public static string? SuggestedSaveFileName(string? displayName)
    {
        return TryNormalizeFileName(displayName, DefaultExtension, out var fileName) ? fileName : null;
    }

    public static bool TryNormalizeFileName(string? requested, string expectedExtension, out string fileName)
    {
        fileName = "";
        if (string.IsNullOrWhiteSpace(requested))
            return false;

        var extension = string.IsNullOrWhiteSpace(expectedExtension)
            ? DefaultExtension
            : expectedExtension.StartsWith('.') ? expectedExtension : "." + expectedExtension;

        var name = requested.Trim().TrimEnd('.', ' ');
        if (name.Length == 0)
            return false;

        if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            name = name[..^extension.Length].TrimEnd('.', ' ');
        if (name.Length == 0)
            return false;

        if (!IsValidStem(name))
            return false;

        fileName = name + extension;
        if (fileName.Length > 255)
            return false;
        return true;
    }

    public static OfflineFileRenameResult Apply(
        OfflineFileSet files,
        Guid id,
        string? requested,
        Func<string, bool>? pathExists = null,
        Action<string, string>? move = null)
    {
        var entry = files.Files.FirstOrDefault(f => f.Id == id);
        if (entry is null)
            return new(OfflineFileRenameStatus.NotFound, "", "");

        var previousPath = entry.FilePath;
        var previousName = entry.DisplayName;
        if (!TryNormalizeFileName(requested, PreferredExtension(entry), out var fileName))
            return new(OfflineFileRenameStatus.InvalidName, previousName, previousPath, previousPath);

        if (entry.IsUnsavedCapture || string.IsNullOrWhiteSpace(entry.FilePath))
        {
            if (files.Files.Any(f => f.Id != id &&
                    string.Equals(f.DisplayName, fileName, StringComparison.OrdinalIgnoreCase)))
            {
                return new(OfflineFileRenameStatus.Conflict, previousName, previousPath, previousPath, fileName);
            }

            if (string.Equals(previousName, fileName, StringComparison.Ordinal))
                return new(OfflineFileRenameStatus.Unchanged, previousName, previousPath, previousPath);

            return files.TrySetDisplayName(id, fileName)
                ? new(OfflineFileRenameStatus.Success, fileName, previousPath, previousPath)
                : new(OfflineFileRenameStatus.NotFound, previousName, previousPath, previousPath);
        }

        if (string.IsNullOrWhiteSpace(entry.FilePath))
            return new(OfflineFileRenameStatus.IoFailure, previousName, previousPath, previousPath, "Missing file path.");

        var directory = Path.GetDirectoryName(entry.FilePath);
        if (string.IsNullOrWhiteSpace(directory))
            return new(OfflineFileRenameStatus.IoFailure, previousName, previousPath, previousPath, "Missing directory.");

        var destination = Path.Combine(directory, fileName);
        var samePath = PathsEqual(entry.FilePath, destination);
        var exists = pathExists ?? File.Exists;
        var moveFile = move ?? File.Move;

        if (files.Files.Any(f => f.Id != id && (
                PathsEqual(f.FilePath, destination) ||
                string.Equals(f.DisplayName, fileName, StringComparison.OrdinalIgnoreCase))))
        {
            return new(OfflineFileRenameStatus.Conflict, previousName, previousPath, previousPath, fileName);
        }

        if (!samePath && exists(destination))
            return new(OfflineFileRenameStatus.Conflict, previousName, previousPath, previousPath, fileName);

        if (samePath && string.Equals(Path.GetFileName(entry.FilePath), fileName, StringComparison.Ordinal)
            && string.Equals(previousName, fileName, StringComparison.Ordinal))
        {
            return new(OfflineFileRenameStatus.Unchanged, previousName, previousPath, previousPath);
        }

        try
        {
            if (samePath)
                MoveCaseOnly(entry.FilePath, destination, moveFile);
            else
                moveFile(entry.FilePath, destination);
        }
        catch (Exception ex)
        {
            return new(OfflineFileRenameStatus.IoFailure, previousName, previousPath, previousPath, ex.Message);
        }

        if (!files.UpdateIdentity(id, destination))
            return new(OfflineFileRenameStatus.NotFound, previousName, previousPath, previousPath);

        return new(OfflineFileRenameStatus.Success, fileName, destination, previousPath);
    }

    private static bool IsValidStem(string stem)
    {
        if (stem is "." or "..")
            return false;
        if (ReservedStems.Contains(stem))
            return false;
        if (stem.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return false;
        foreach (var ch in stem)
        {
            if (ch < 32 || "<>:\"/\\|?*".Contains(ch))
                return false;
        }
        return true;
    }

    private static bool PathsEqual(string left, string right)
    {
        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static void MoveCaseOnly(string source, string destination, Action<string, string> move)
    {
        if (string.Equals(source, destination, StringComparison.Ordinal))
            return;

        var directory = Path.GetDirectoryName(source)!;
        var temp = Path.Combine(directory, ".cmts-rename-" + Guid.NewGuid().ToString("N") + Path.GetExtension(destination));
        move(source, temp);
        try
        {
            move(temp, destination);
        }
        catch
        {
            try { move(temp, source); }
            catch (Exception rollback)
            {
                throw new IOException("Rename failed and the original file could not be restored: " + rollback.Message);
            }
            throw;
        }
    }
}
