using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elastic.Clients.Elasticsearch;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Windlet.Synchroniser.Tests.Fakes;

/// <summary>
/// A small Elasticsearch over real HTTP, so the REAL <c>DocumentRepo</c> — its write buffer, its flush, its reads —
/// is what a test exercises, through the real client. It speaks the handful of endpoints the repos use (get, index,
/// delete, bulk, search and delete by query with ids / term / bool, index exists / create / refresh) and can be told to fail: the whole
/// cluster down, the bulk endpoint answering a status, one document answering a status inside a bulk.
/// </summary>
public sealed class FakeElasticsearch : IDisposable
{
    private readonly WebApplication _app;
    private readonly object _gate = new();
    private readonly Dictionary<string, Dictionary<string, string>> _indices = new(StringComparer.Ordinal);
    private static readonly object Shards = new { total = 1, successful = 1, failed = 0 };

    public ElasticsearchClient Client { get; }

    /// <summary>Every request answers 503.</summary>
    public bool Down { get; set; }
    /// <summary>The bulk endpoint answers this status instead of doing the work.</summary>
    public int? BulkStatus { get; set; }
    /// <summary>Inside a bulk, the operation on this document id answers this status and is not applied.</summary>
    public Dictionary<string, int> BulkItemStatus { get; } = new();
    /// <summary>The next this many writes of one document (PUT or POST to _doc, a bulk) answer <see cref="FailWritesWith"/> and are not applied.</summary>
    public int FailNextWrites { get; set; }
    public int FailWritesWith { get; set; } = 503;
    /// <summary>The body each index was created with, by index.</summary>
    public Dictionary<string, JsonNode?> CreatedWith { get; } = new(StringComparer.Ordinal);
    /// <summary>"METHOD /path" of every request received, in order.</summary>
    public List<string> Requests { get; } = [];
    /// <summary>Requests the fake could not make sense of — its own shortcomings, never the code under test's.</summary>
    public List<string> Faults { get; } = [];

    public FakeElasticsearch()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        _app.Run(Handle);
        _app.StartAsync().GetAwaiter().GetResult();
        Client = new ElasticsearchClient(new ElasticsearchClientSettings(new Uri(_app.Urls.First())));
    }

    public void Dispose() => _app.DisposeAsync().AsTask().GetAwaiter().GetResult();

    // ── what a test looks at ─────────────────────────────────────────────────

    public JsonNode? Source(string index, string id)
    {
        lock (_gate)
            return _indices.TryGetValue(index, out var docs) && docs.TryGetValue(id, out var json) ? JsonNode.Parse(json) : null;
    }

    public bool Has(string index, string id) => Source(index, id) is not null;

    public int Count(string index)
    {
        lock (_gate) return _indices.TryGetValue(index, out var docs) ? docs.Count : 0;
    }

    public IReadOnlyList<string> IndicesHolding(string id)
    {
        lock (_gate) return _indices.Where(i => i.Value.ContainsKey(id)).Select(i => i.Key).OrderBy(n => n, StringComparer.Ordinal).ToList();
    }

    public int RequestsTo(string method, string pathSuffix)
    {
        lock (_gate) return Requests.Count(r => r.StartsWith(method + " ", StringComparison.Ordinal) && r.EndsWith(pathSuffix, StringComparison.Ordinal));
    }

    /// <summary>Puts a document straight into an index, behind the repo's back — what Elasticsearch already held.</summary>
    public void Seed(string index, string id, object source)
    {
        lock (_gate) Docs(index)[id] = JsonSerializer.Serialize(source, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    // ── the server ───────────────────────────────────────────────────────────

    private async Task Handle(HttpContext context)
    {
        var method = context.Request.Method;
        var path = context.Request.Path.Value ?? "/";
        // The client compresses some request bodies (a bulk): read them as it sent them.
        var gzipped = context.Request.Headers.ContentEncoding.ToString().Contains("gzip", StringComparison.OrdinalIgnoreCase);
        await using var content = gzipped ? new System.IO.Compression.GZipStream(context.Request.Body, System.IO.Compression.CompressionMode.Decompress) : context.Request.Body;
        using var reader = new StreamReader(content, Encoding.UTF8);
        var body = await reader.ReadToEndAsync();

        int status;
        string answer;
        lock (_gate)
        {
            Requests.Add($"{method} {path}");
            try
            {
                (status, answer) = Down ? Error(503, "unavailable_exception", "the cluster is down") : Route(method, path, body);
            }
            catch (NotSupportedException e)
            {
                (status, answer) = Error(400, "parsing_exception", e.Message);
            }
            catch (Exception e)
            {
                // The fake itself tripped: say so where a test will see it, instead of an anonymous 500.
                Faults.Add($"{method} {path}: {e.GetType().Name}: {e.Message} | body: {body}");
                (status, answer) = Error(500, "fake_fault", e.Message);
            }
        }

        context.Response.Headers["X-Elastic-Product"] = "Elasticsearch";
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        if (!HttpMethods.IsHead(method))
            await context.Response.WriteAsync(answer);
    }

    private (int, string) Route(string method, string path, string body)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();

        var writes = (parts.Length >= 1 && parts[^1] == "_bulk") || (parts.Length == 3 && parts[1] == "_doc" && method is "PUT" or "POST");
        if (writes && FailNextWrites > 0)
        {
            FailNextWrites--;
            // Elasticsearch's own words name the document and quote the value it could not take: so do the fake's.
            return Error(FailWritesWith, FailWritesWith == 400 ? "document_parsing_exception" : "unavailable_exception",
                $"failed to parse field [agentLabel] of type [date] in document with id '{(parts.Length == 3 ? parts[2] : "?")}'. Preview of field's value: 'person@company.com'");
        }
        if (parts.Length >= 1 && parts[^1] == "_bulk")
            return Bulk(parts.Length == 2 ? parts[0] : null, body);
        if (parts.Length == 2 && parts[1] == "_refresh")
            return (200, Json(new { _shards = Shards }));
        if (parts.Length == 2 && parts[1] == "_search")
            return Search(parts[0], body);
        if (parts.Length == 2 && parts[1] == "_delete_by_query")
            return DeleteByQuery(parts[0], body);

        if (parts.Length == 3 && parts[1] == "_doc")
        {
            var (index, id) = (parts[0], parts[2]);
            switch (method)
            {
                case "GET":
                    if (!_indices.TryGetValue(index, out var docs))
                        return Error(404, "index_not_found_exception", $"no such index [{index}]");
                    return docs.TryGetValue(id, out var source)
                        ? (200, Json(new { _index = index, _id = id, _version = 1, _seq_no = 0, _primary_term = 1, found = true, _source = JsonNode.Parse(source) }))
                        : (404, Json(new { _index = index, _id = id, found = false }));
                case "PUT" or "POST":
                    var created = !Docs(index).ContainsKey(id);
                    Docs(index)[id] = body;
                    return (created ? 201 : 200, Json(Written(index, id, created ? "created" : "updated")));
                case "DELETE":
                    var removed = _indices.TryGetValue(index, out var held) && held.Remove(id);
                    return (removed ? 200 : 404, Json(Written(index, id, removed ? "deleted" : "not_found")));
            }
        }

        if (parts.Length == 1)
        {
            var index = parts[0];
            switch (method)
            {
                case "HEAD":
                    return (_indices.ContainsKey(index) ? 200 : 404, "");
                case "PUT":
                    if (_indices.ContainsKey(index))
                        return Error(400, "resource_already_exists_exception", $"index [{index}] already exists");
                    Docs(index);
                    CreatedWith[index] = string.IsNullOrWhiteSpace(body) ? null : JsonNode.Parse(body);
                    return (200, Json(new { acknowledged = true, shards_acknowledged = true, index }));
                case "DELETE":
                    return _indices.Remove(index) ? (200, Json(new { acknowledged = true })) : Error(404, "index_not_found_exception", $"no such index [{index}]");
            }
        }

        throw new NotSupportedException($"the fake Elasticsearch does not speak {method} {path}");
    }

    private (int, string) Bulk(string? defaultIndex, string body)
    {
        if (BulkStatus is { } failing)
            return Error(failing, "unavailable_exception", $"bulk answered {failing}");

        var lines = body.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        // Elasticsearch refuses a whole bulk whose any id is over 512 bytes, naming the id.
        foreach (var line in lines)
            if (JsonNode.Parse(line) is JsonObject { Count: 1 } action && action.Single().Value?["_id"]?.GetValue<string>() is { } tooLong && Encoding.UTF8.GetByteCount(tooLong) > 512)
                return Error(400, "action_request_validation_exception", $"Validation Failed: 1: id [{tooLong}] is too long, must be no longer than 512 bytes but was: {Encoding.UTF8.GetByteCount(tooLong)};");
        var items = new JsonArray();
        var errors = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var action = JsonNode.Parse(lines[i])!.AsObject().Single();
            var meta = action.Value!.AsObject();
            var index = meta["_index"]?.GetValue<string>() ?? defaultIndex ?? throw new NotSupportedException("a bulk operation with no index");
            var id = meta["_id"]!.GetValue<string>();
            var source = action.Key == "delete" ? null : lines[++i];

            JsonObject item;
            if (BulkItemStatus.TryGetValue(id, out var status))
            {
                errors = true;
                item = new JsonObject
                {
                    ["_index"] = index, ["_id"] = id, ["status"] = status,
                    ["error"] = new JsonObject
                    {
                        ["type"] = status == 400 ? "document_parsing_exception" : "es_rejected_execution_exception",
                        ["reason"] = $"failed to parse field [agentLabel] of type [date] in document with id '{id}'. Preview of field's value: 'person@company.com'"
                    }
                };
            }
            else if (source is null)
            {
                var removed = _indices.TryGetValue(index, out var held) && held.Remove(id);
                item = JsonSerializer.SerializeToNode(Written(index, id, removed ? "deleted" : "not_found"))!.AsObject();
                item["status"] = removed ? 200 : 404;
            }
            else
            {
                var created = !Docs(index).ContainsKey(id);
                Docs(index)[id] = source;
                item = JsonSerializer.SerializeToNode(Written(index, id, created ? "created" : "updated"))!.AsObject();
                item["status"] = created ? 201 : 200;
            }
            items.Add(new JsonObject { [action.Key] = item });
        }
        return (200, new JsonObject { ["took"] = 1, ["errors"] = errors, ["items"] = items }.ToJsonString());
    }

    private (int, string) Search(string indexPattern, string body)
    {
        // As Elasticsearch: a search naming an index that does not exist (no wildcard) is a 404.
        if (indexPattern.Split(',').FirstOrDefault(p => !p.EndsWith('*') && !_indices.ContainsKey(p)) is { } missing)
            return Error(404, "index_not_found_exception", $"no such index [{missing}]");
        var request = string.IsNullOrWhiteSpace(body) ? new JsonObject() : JsonNode.Parse(body)!.AsObject();
        var size = request["size"]?.GetValue<int>() ?? 10;
        var query = request["query"];

        var hits = new List<object>();
        foreach (var (index, docs) in _indices.OrderBy(i => i.Key, StringComparer.Ordinal))
        {
            if (!indexPattern.Split(',').Any(p => Matches(p, index))) continue;
            foreach (var (id, source) in docs.OrderBy(d => d.Key, StringComparer.Ordinal))
                if (query is null || Satisfies(query, id, JsonNode.Parse(source)!.AsObject()))
                    hits.Add(new { _index = index, _id = id, _score = 1.0, _source = JsonNode.Parse(source) });
        }
        return (200, Json(new
        {
            took = 1,
            timed_out = false,
            _shards = new { total = 1, successful = 1, skipped = 0, failed = 0 },
            hits = new { total = new { value = hits.Count, relation = "eq" }, max_score = 1.0, hits = hits.Take(size) }
        }));
    }

    private (int, string) DeleteByQuery(string index, string body)
    {
        var query = JsonNode.Parse(body)!["query"] ?? throw new NotSupportedException("a delete by query with no query");
        if (!_indices.TryGetValue(index, out var docs))
            return Error(404, "index_not_found_exception", $"no such index [{index}]");
        var gone = docs.Where(d => Satisfies(query, d.Key, JsonNode.Parse(d.Value)!.AsObject())).Select(d => d.Key).ToList();
        foreach (var id in gone) docs.Remove(id);
        return (200, Json(new { took = 1, timed_out = false, total = gone.Count, deleted = gone.Count, batches = 1, version_conflicts = 0, noops = 0, failures = Array.Empty<object>() }));
    }

    private static bool Matches(string pattern, string index) =>
        pattern.EndsWith('*') ? index.StartsWith(pattern[..^1], StringComparison.Ordinal) : pattern == index;

    // The query DSL the repos use: ids, term (the .keyword sub-field is the field itself here), bool, match_all.
    private static bool Satisfies(JsonNode query, string id, JsonObject source)
    {
        var (kind, clause) = query.AsObject().Single();
        switch (kind)
        {
            case "match_all":
                return true;
            case "ids":
                return clause!["values"]!.AsArray().Any(v => v!.GetValue<string>() == id);
            case "term":
                var (field, condition) = clause!.AsObject().Single();
                var wanted = condition is JsonObject o ? o["value"] : condition;
                var name = field.EndsWith(".keyword", StringComparison.Ordinal) ? field[..^".keyword".Length] : field;
                return source[name] is { } actual && actual.ToString() == wanted?.ToString();
            case "bool":
                var b = clause!.AsObject();
                if (Clauses(b["must"]).Concat(Clauses(b["filter"])).Any(c => !Satisfies(c, id, source))) return false;
                if (Clauses(b["must_not"]).Any(c => Satisfies(c, id, source))) return false;
                var should = Clauses(b["should"]).ToList();
                if (should.Count == 0) return true;
                var minimum = b["minimum_should_match"] is { } m ? int.Parse(m.ToString()) : 0;
                return should.Count(c => Satisfies(c, id, source)) >= minimum;
            default:
                throw new NotSupportedException($"the fake Elasticsearch does not evaluate a '{kind}' query");
        }
    }

    private static IEnumerable<JsonNode> Clauses(JsonNode? node) => node switch
    {
        null => [],
        JsonArray array => array.Select(n => n!),
        _ => [node]
    };

    private Dictionary<string, string> Docs(string index)
    {
        if (!_indices.TryGetValue(index, out var docs))
            _indices[index] = docs = new Dictionary<string, string>(StringComparer.Ordinal);
        return docs;
    }

    private static object Written(string index, string id, string result) =>
        new { _index = index, _id = id, _version = 1, result, _shards = Shards, _seq_no = 0, _primary_term = 1 };

    private static (int, string) Error(int status, string type, string reason) =>
        (status, Json(new { error = new { root_cause = new[] { new { type, reason } }, type, reason }, status }));

    private static string Json(object value) => JsonSerializer.Serialize(value);
}
