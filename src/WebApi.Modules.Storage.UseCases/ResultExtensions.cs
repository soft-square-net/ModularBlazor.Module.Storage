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

/// <summary>Messages shared by the use cases (English; the client module translates what it shows).</summary>
public static class StorageMessages
{
    public const string Denied = "Access is denied.";
    public const string NotFound = "The item does not exist, or it is in the recycle bin.";
    public static string NameTaken(string name) => $"There is already an item named '{name}' in this folder.";
    public static string QuotaExceeded(long quota) =>
        $"Not enough space: the storage quota is {quota.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} bytes.";
}
