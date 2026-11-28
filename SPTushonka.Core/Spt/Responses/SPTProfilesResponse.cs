namespace SPTarkov.Core.SPT.Responses;

public record SPTProfilesResponse : IResponse<List<MiniProfile>>
{
    public List<MiniProfile>? Response { get; set; } = [];

    /// <summary>
    ///     The server hides its profiles, so players log in by username
    /// </summary>
    public bool HideProfiles { get; set; }
}
