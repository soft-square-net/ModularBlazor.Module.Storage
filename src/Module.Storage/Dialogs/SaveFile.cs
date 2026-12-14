using System.Text;
using soft.square.net.WebApi.Modules.Storage.Client;

namespace soft.square.net.Module.Storage.Dialogs;

/// <summary>
/// The rules of the save-file dialog (<see cref="StorageDialogs.SaveFile"/>), apart from its page so they can be tested:
/// the caller's content, the name as Storage keeps it, the item a name would replace, and the upload itself.
/// </summary>
internal static class SaveFile
{
    // StorageRights (NTFS): CreateFiles / WriteData.
    internal const int CreateFiles = 0x2;

    private static readonly char[] Invalid = ['\\', '/', ':', '*', '?', '"', '<', '>', '|'];

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>What a name breaks, as Storage's API checks it (ItemNames.Require); null when it is valid.</summary>
    public enum NameProblem { Empty, TooLong, Characters, ReservedName }

    /// <summary>The bytes to save: <c>text</c> as UTF-8, else <c>base64</c>; null when neither is given (or base64 is bad).</summary>
    public static byte[]? Content(string? text, string? base64)
    {
        if (text is not null) return Encoding.UTF8.GetBytes(text);
        if (base64 is null) return null;
        try { return Convert.FromBase64String(base64); }
        catch (FormatException) { return null; }
    }

    /// <summary>The name as Storage keeps it: NFC, trailing spaces and dots removed.</summary>
    public static string Clean(string? name) => (name ?? "").Normalize(NormalizationForm.FormC).Trim().TrimEnd(' ', '.');

    public static NameProblem? Check(string name)
    {
        if (name.Length == 0) return NameProblem.Empty;
        if (name.Length > 255) return NameProblem.TooLong;
        if (name.IndexOfAny(Invalid) >= 0 || name.Any(char.IsControl)) return NameProblem.Characters;
        if (Reserved.Contains(name.Split('.')[0].TrimEnd())) return NameProblem.ReservedName;
        return null;
    }

    /// <summary>The item of the open folder that has this name (case and Unicode form ignored, as Storage compares).</summary>
    public static ItemDto? Existing(FolderView? folder, string name)
    {
        if (folder is null || name.Length == 0) return null;
        var key = Key(name);
        return folder.Items.FirstOrDefault(i => Key(i.Name) == key);
    }

    private static string Key(string name) => name.Normalize(NormalizationForm.FormC).ToUpperInvariant();

    /// <summary>Whether the user may add files to the folder.</summary>
    public static bool CanAdd(FolderView? folder) => folder is not null && (folder.Folder.Rights & CreateFiles) == CreateFiles;

    /// <summary>
    /// Uploads the bytes into the folder under the name, chunk by chunk. <paramref name="replace"/> false refuses a taken
    /// name (409, before any byte is sent); true makes the file there a new version of it; <paramref name="conflict"/>, when
    /// given, decides instead (keep both: the new file gets a number). An upload that fails is cancelled.
    /// </summary>
    public static async Task<ItemDto> UploadAsync(StorageClient api, Guid folderId, string name, string? contentType, byte[] bytes,
        bool replace, CancellationToken ct = default, NameConflict? conflict = null)
    {
        var upload = await api.StartUploadAsync(new StartUploadCommand
        {
            FolderId = folderId, Name = name, Size = bytes.Length, ContentType = contentType,
            Conflict = conflict ?? (replace ? NameConflict.Replace : NameConflict.Fail),
        }, ct);
        try
        {
            for (long offset = 0; offset < bytes.Length; offset += upload.ChunkSize)
            {
                var length = (int)Math.Min(upload.ChunkSize, bytes.Length - offset);
                using var chunk = new MemoryStream(bytes, (int)offset, length, writable: false);
                await api.WriteChunkAsync(upload.Id, offset, new FileParameter(chunk, name, "application/octet-stream"), ct);
            }
            return await api.CompleteUploadAsync(upload.Id, ct);
        }
        catch
        {
            try { await api.CancelUploadAsync(upload.Id, CancellationToken.None); } catch (Exception) { /* it expires by itself */ }
            throw;
        }
    }

    /// <summary>The dialog's answer.</summary>
    public static object Result(ItemDto file, Guid folderId, bool replaced) => new
    {
        id = file.Id.ToString(),
        name = file.Name,
        size = file.Size,
        contentType = file.ContentType,
        version = file.CurrentVersion,
        folderId = folderId.ToString(),
        replaced,
    };
}
