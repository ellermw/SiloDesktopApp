using System.Text.Json.Serialization;
using SiloPlayer.Core.Api;

namespace SiloPlayer.Core.Models.Requests;

/// <summary>Whether this viewer can list a person's titles outside the library (official #6929).</summary>
public sealed class PersonMissingTitlesCapability
{
    public string? State { get; set; }
    public bool? Allowed { get; set; }

    [JsonIgnore] public bool CanList => State == "available" && Allowed == true;
}

/// <summary>A title outside the library: a Discover result with the person's roles on it.</summary>
public sealed class PersonMissingTitle : RequestMediaResult
{
    public List<string>? Roles { get; set; }

    [JsonIgnore] public string RolesText => string.Join(", ", (Roles ?? []).Where(role => !string.IsNullOrWhiteSpace(role)));
}

/// <summary>One page of <c>listPersonMissingTitles</c>.</summary>
public sealed class PersonMissingTitlesResponse
{
    public bool TmdbLinked { get; set; }
    public List<PersonMissingTitle>? Items { get; set; }
    public BrowsePage? Page { get; set; }
}
