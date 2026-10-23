using Windlet.Synchroniser.Contracts;

namespace Windlet.Synchroniser.Core;

public class SyncroniserParams<T> where T : class
{
    // Primary constructor with all optional parameters
    public SyncroniserParams(
        object eventStoreConnection,
        string callingNamespace,
        int catchupFrom,
        IMultiTenantIndexer<T>? indexer = null,
        object? positionRepository = null,
        object? position = null,
        string? webSocketServerUrl = null,
        HashSet<string>? ignoresSources = null,
        string? streamPrefix = null)
    {
        StreamPrefix = streamPrefix;
        EventStoreConnection = eventStoreConnection;
        CallingNamespace = callingNamespace;
        CatchupFrom = catchupFrom;
        Indexer = indexer;
        PositionRepository = positionRepository;
        Position = position;
        WebSocketServerUrl = webSocketServerUrl;
        IgnoresSources = ignoresSources ?? [];
    }
    
    public SyncroniserParams(object eventStoreConnection, IMultiTenantIndexer<T> indexer, object positionRepository,
        object position, string callingNamespace, int catchupFrom)
        : this(eventStoreConnection, callingNamespace, catchupFrom, indexer, positionRepository, position) { }

    public SyncroniserParams(object eventStoreConnection, string webSocketServerUrl, IMultiTenantIndexer<T> indexer, object positionRepository,
        object position, string callingNamespace, int catchupFrom)
        : this(eventStoreConnection, callingNamespace, catchupFrom, indexer, positionRepository, position, webSocketServerUrl: webSocketServerUrl) { }

    public dynamic EventStoreConnection { get; }
    public dynamic? PositionRepository { get; }
    public dynamic? Position { get; }
    public IMultiTenantIndexer<T>? Indexer { get; }
    public string CallingNamespace { get; }
    public string? WebSocketServerUrl { get; }
    public int CatchupFrom { get; }
    public HashSet<string> IgnoresSources { get; } = [];
    /// <summary>When set, the $all subscription is filtered server-side to streams starting with this (Windlet's categories on a shared store).</summary>
    public string? StreamPrefix { get; }
}