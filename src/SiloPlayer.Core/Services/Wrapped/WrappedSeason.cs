namespace SiloPlayer.Core.Services.Wrapped;

/// <summary>The 15 local dates on either side of New Year's Day belong to one recap (official <c>wrappedSeason.ts</c>).</summary>
public static class WrappedSeason
{
    public static int? YearFor(DateTime local) => local switch
    {
        { Month: 12, Day: >= 17 } => local.Year,
        { Month: 1, Day: <= 16 } => local.Year - 1,
        _ => null,
    };
}
