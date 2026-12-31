namespace DaHub.Core.Directory;

/// <summary>
/// One existing directory account as read from AD, with its Entra link when synchronized. Attributes may be missing;
/// the importer decides what is usable.
/// </summary>
public sealed record DirectoryUser(Guid ObjectGuid, string? EntraObjectId, string? GivenName, string? Surname,
    string? SamAccountName, string? Mail, string? EmployeeType, bool Enabled);

/// <summary>Read-only directory lookup for WRK-02 imports. Implementations never write accounts or memberships.</summary>
public interface IDirectoryReader
{
    /// <summary>Accounts whose name, username or email contains <paramref name="term"/>, at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<DirectoryUser>> SearchAsync(string? term, int limit, CancellationToken cancellationToken);

    /// <summary>The accounts with these object GUIDs; unknown GUIDs are omitted.</summary>
    Task<IReadOnlyList<DirectoryUser>> GetAsync(IReadOnlyCollection<Guid> objectGuids, CancellationToken cancellationToken);
}
