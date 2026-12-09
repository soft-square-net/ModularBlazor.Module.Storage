namespace soft.square.net.WebApi.Modules.Storage.UseCases;

public static class ResultExtensions
{
    /// <summary>A failed result as a <see cref="Result{T}"/> of another type: same status, same messages.</summary>
    public static Result<T> As<T>(this Ardalis.Result.IResult failure) => failure.Status switch
    {
        ResultStatus.Forbidden => Result<T>.Forbidden([.. failure.Errors]),
        ResultStatus.NotFound => Result<T>.NotFound([.. failure.Errors]),
        ResultStatus.Conflict => Result<T>.Conflict([.. failure.Errors]),
        ResultStatus.Unauthorized => Result<T>.Unauthorized([.. failure.Errors]),
        ResultStatus.Invalid => Result<T>.Invalid([.. failure.ValidationErrors]),
        ResultStatus.Ok => throw new InvalidOperationException("Only a failed result converts."),
        _ => Result<T>.Error(new ErrorList([.. failure.Errors]))
    };
}

/// <summary>
/// A file (version) that was withdrawn: the answer is <c>410 Gone</c>, never cached (<c>Cache-Control: no-store</c>).
/// Ardalis has no such status, so it is an error result carrying <see cref="Marker"/> among its messages (the endpoints
/// leave the marker out of the problem's detail).
/// </summary>
public static class Gone
{
    public const string Marker = "[storage:withdrawn]";

    public static string Message(string name) => $"'{name}' has been withdrawn and is no longer available.";

    public static Result<T> Of<T>(string name) => Result<T>.Error(new ErrorList([Message(name), Marker]));

    public static Result Of(string name) => Result.Error(new ErrorList([Message(name), Marker]));

    public static bool Is(Ardalis.Result.IResult result) => result.Status == ResultStatus.Error && result.Errors.Contains(Marker);
}

/// <summary>
/// A Deep-tier file whose bytes must be restored before they are read: <c>409 Conflict</c> with the problem's <c>code</c> extension
/// <c>restore-required</c>; the client offers "Request restore". An error result carrying <see cref="Marker"/> (left out of the detail).
/// </summary>
public static class RestoreRequired
{
    public const string Marker = "[storage:restore-required]";
    public const string Code = "restore-required";

    public static string Message(string name) => $"'{name}' is in the Deep tier and must be restored before it can be opened: request a restore.";

    public static Result<T> Of<T>(string name) => Result<T>.Conflict(Message(name), Marker);

    public static Result Of(string name) => Result.Conflict(Message(name), Marker);

    public static bool Is(Ardalis.Result.IResult result) => result.Status == ResultStatus.Conflict && result.Errors.Contains(Marker);
}

/// <summary>Messages shared by the use cases (English; the client module translates what it shows).</summary>
public static class StorageMessages
{
    public const string Denied = "Access is denied.";
    public const string NotFound = "The item does not exist, or it is in the recycle bin.";
    public static string NameTaken(string name) => $"There is already an item named '{name}' in this folder.";
    public static string QuotaExceeded(long quota) =>
        $"Not enough space: the storage quota is {quota.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} bytes.";
}
