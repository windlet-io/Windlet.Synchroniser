namespace Windlet.Synchroniser.Contracts;

/// <summary>
/// A document kept in an index several partitions share (one index for every account, Windlet's): the store writes the
/// partition the document was indexed under onto it, so a reader filters a search on it, and stores it under an id the
/// partition qualifies, so two partitions holding the same document id never meet.
/// </summary>
public interface IPartitionedDocument : IDocument
{
    /// <summary>The partition the store wrote the document under (the account's id, lowercased; the platform's own partition for what belongs to nobody yet). Set by the store, never by a fold.</summary>
    string? Partition { get; set; }
}
