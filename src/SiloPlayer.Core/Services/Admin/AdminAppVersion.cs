namespace SiloPlayer.Core.Services.Admin;

/// <summary>An app version with its build, the way the apps' own About screens write it (official <c>lib/appVersion.ts</c>).</summary>
public static class AdminAppVersion
{
    /// <summary>"1.3.0 (31)". The build stands alone when no version was reported and is left out when it repeats the version; "" when neither was.</summary>
    public static string Format(string? version, string? build)
    {
        var v = version?.Trim() ?? "";
        var b = build?.Trim() ?? "";
        if (b.Length == 0 || b == v) return v;
        return v.Length > 0 ? v + " (" + b + ")" : "(" + b + ")";
    }
}
