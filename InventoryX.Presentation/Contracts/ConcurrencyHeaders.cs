using InventoryX.Application.Exceptions;

namespace InventoryX.Presentation.Contracts;

/// <summary>Builds and validates strong ETags for guarded aggregate mutations.</summary>
public static class ConcurrencyHeaders
{
    public const string IfMatch = "If-Match";
    public const string ETag = "ETag";

    public static string Format(string version)
    {
        if (string.IsNullOrWhiteSpace(version) || version.Contains('"'))
            throw new ArgumentException("A non-empty opaque version token is required.", nameof(version));
        return $"\"{version}\"";
    }

    public static void SetResponseVersion(HttpResponse response, string version) =>
        response.Headers.ETag = Format(version);

    public static string RequireExpectedVersion(HttpRequest request)
    {
        if (!request.Headers.TryGetValue(IfMatch, out var values) || values.Count != 1 ||
            string.IsNullOrWhiteSpace(values[0]))
            throw new PreconditionRequiredException();

        var header = values[0]!.Trim();
        if (header.Length < 3 || header[0] != '"' || header[^1] != '"' || header.StartsWith("W/", StringComparison.Ordinal))
            throw new ConflictException("The If-Match header must contain one strong ETag.");
        return header[1..^1];
    }

    public static void EnsureCurrentVersion(string expectedVersion, string currentVersion)
    {
        if (!string.Equals(expectedVersion, currentVersion, StringComparison.Ordinal))
            throw new StaleRecordVersionException();
    }
}
