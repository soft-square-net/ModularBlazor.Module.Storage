using System.Collections;
using System.Reflection;
using System.Text.Json;
using soft.square.net.ModularBlazor.Abstractions;

namespace soft.square.net.Module.Storage.OpenWith;

/// <summary>
/// The platform's "open with" registry (<c>IFileHandlers</c>) as the host provides it, reached by name while this module
/// builds on a platform package that does not have it yet (this module's package pin is older than Platform preview.21).
/// The handlers cross as JSON, so nothing here depends on the platform's types.
/// <list type="bullet">
/// <item>A host without the registry (older than preview.21), or whose registry cannot list every handler (no
/// <c>IFileHandlers.All</c>, added for menus that are made once): <see cref="All"/> answers null and the File Browser
/// falls back to Storage's own handlers (StorageFileHandlers.cs).</item>
/// </list>
/// When the module moves to platform packages that have <c>All</c>: inject <c>IFileHandlers</c> and delete this class.
/// </summary>
public static class HostFileHandlers
{
    private const string ContractName = "soft.square.net.ModularBlazor.Abstractions.Files.IFileHandlers";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The platform's contract in the host's ModularBlazor.Abstractions, or null on an older host.</summary>
    internal static Type? Contract() => typeof(IModuleDialogs).Assembly.GetType(ContractName, throwOnError: false);

    /// <summary>
    /// Every handler the user may use (the host leaves out those whose permissions the user holds none of), or null when
    /// the host cannot say.
    /// </summary>
    public static IReadOnlyList<OpenWithHandler>? All(IServiceProvider services)
    {
        try
        {
            if (Contract() is not { } contract || services.GetService(contract) is not { } registry) return null;
            return All(registry, contract.GetMethod("All", [typeof(string)]));
        }
        catch (Exception) { return null; }
    }

    /// <summary>Calls <c>All(null)</c> on a registry and reads its handlers; null when it has no such method or it fails.</summary>
    internal static IReadOnlyList<OpenWithHandler>? All(object registry, MethodInfo? all)
    {
        if (all is null) return null;
        try
        {
            if (all.Invoke(registry, [null]) is not IEnumerable list) return null;
            return list.Cast<object>().Select(Read).OfType<OpenWithHandler>().ToList();
        }
        catch (Exception) { return null; }
    }

    /// <summary>The platform's FileHandlerInfo as JSON, read back as this module's copy.</summary>
    internal static OpenWithHandler? Read(object handler)
    {
        try { return JsonSerializer.Deserialize<OpenWithHandler>(JsonSerializer.Serialize(handler, handler.GetType(), Json), Json); }
        catch (Exception ex) when (ex is JsonException or NotSupportedException) { return null; }
    }
}
