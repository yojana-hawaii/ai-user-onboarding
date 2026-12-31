namespace DaHub.Core.Lookups;

public interface ILookupEntity
{
    int Id { get; }
    bool IsActive { get; set; }
    DateTime CreatedAt { get; set; }
    DateTime UpdatedAt { get; set; }
}
