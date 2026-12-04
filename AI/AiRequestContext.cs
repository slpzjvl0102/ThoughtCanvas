using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace ThoughtCanvas;

public sealed class AiRequestContext
{
    public List<object> Parts { get; } = [];
    public Dictionary<string, string> Fingerprints { get; } = [];
    public Dictionary<string, string> DecodeIds { get; } = [];
    public HashSet<string> ReusedSourceIds { get; } = [];
    public AiRequestMetrics Metrics { get; } = new();
    // 부분 갱신 (v0.8.1): true면 바뀐 Topic만 출력하도록 요청합니다. RequiredTopics는 반드시 다시 써야 하는 Topic입니다.
    public bool Partial { get; private set; }
    public List<string> RequiredTopics { get; } = [];
    private static readonly JsonSerializerOptions Compact = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    public static string Json(object? value) => JsonSerializer.Serialize(value, Compact);
    public static string Fingerprint(RegionData r) => Convert.ToHexString(SHA256.HashData(r.Png.Concat(Encoding.UTF8.GetBytes(Json(new { r.X, r.Y, r.Size, r.SourceIds }))).ToArray()));
    public static AiRequestContext Build(Board board, List<RegionData> regions, bool full = false, bool allowPartial = true, bool omitInk = true)
    {
        var context = new AiRequestContext(); var noise = InkNoise.Find(board); var shapes = InkLines.Classify(board);
        var ids = board.AllSourceIds().Concat(board.Analysis?.Ideas.SelectMany(i => i.SourceIds) ?? []).Concat(board.Analysis?.Reviews.SelectMany(r => r.SourceIds) ?? []).Distinct().ToList();
        var alias = ids.Select((id, index) => (id, name: "s" + index)).ToDictionary(x => x.id, x => x.name);
        foreach (var pair in alias) context.DecodeIds[pair.Value] = pair.Key;
        string A(string id) => alias.GetValueOrDefault(id, id);
        var previous = board.Analysis == null ? null : JsonNode.Parse(Json(new
        {
            Ideas = board.Analysis.Ideas.Select(i => new { i.Id, i.Topic, i.Category, i.Content, i.Context, i.Reason, i.Status, i.Evidence, i.SourceIds, i.Relations, i.SourceRevision }),
            // 고립된 실수 점만 가리키는 미해결 검증은 이어 가지 않습니다 (v0.7.9).
            Reviews = board.Analysis.Reviews.Where(r => r.Resolved || r.SourceIds.Count == 0 || !r.SourceIds.All(noise.Contains)).DistinctBy(r => (r.Kind, r.Question, r.Answer, r.Resolved, string.Join(",", r.SourceIds.Order())))
                .Select(r => new { r.Kind, r.Question, r.Answer, r.Resolved, r.SourceIds }),
            board.Analysis.ArchivedDocument
        }));
        RewriteSources(previous, A);
        var alternatives = board.DocumentEdits.Where(e => e.Origin != "user_document" && e.Origin != "history_restore" && e.Text != board.UserDocument)
            .DistinctBy(e => (e.Origin, e.Text)).Select(e => new { e.Origin, e.Text });
        object Box(InkItem i)
        {
            if (i.Points.Count == 0) return new double[] { 0, 0, 0, 0 };
            return new[] { i.Points.Min(p => p.X), i.Points.Min(p => p.Y), i.Points.Max(p => p.X), i.Points.Max(p => p.Y) }.Select(x => Math.Round(x, 2)).ToArray();
        }
        var covered = (board.Analysis?.Ideas.SelectMany(i => i.SourceIds) ?? []).ToHashSet();
        var reviewSources = (board.Analysis?.Reviews.SelectMany(r => r.SourceIds) ?? []).ToHashSet();
        bool unresolvedGlobal = board.Analysis?.Reviews.Any(r => !r.Resolved && r.SourceIds.Count == 0) == true;
        var plan = regions.Select(region =>
        {
            string hash = Fingerprint(region);
            bool reuse = !full && !unresolvedGlobal && region.SourceIds.All(covered.Contains) && !region.SourceIds.Any(reviewSources.Contains)
                && board.Analysis?.RegionFingerprints.GetValueOrDefault(region.Name) == hash;
            return (Region: region, Hash: hash, Reuse: reuse);
        }).ToList();
        // 입력 축소 (v0.8.1): 바뀌지 않은 구역에만 있는 획은 위치 목록을 보내지 않습니다. 그 내용은 PreviousStructuredContext에 있습니다.
        var changedSources = plan.Where(p => !p.Reuse).SelectMany(p => p.Region.SourceIds).ToHashSet();
        bool anyReuse = plan.Any(p => p.Reuse);
        var ink = board.Ink.Where(i => !noise.Contains(i.Id) && (!anyReuse || !omitInk || changedSources.Contains(i.Id))).ToList();
        context.Metrics.InkOmitted = board.Ink.Count(i => !noise.Contains(i.Id)) - ink.Count;
        var pending = board.ProposedDocument == board.UserDocument || board.ProposedDocument == board.Analysis?.Document ? null : board.ProposedDocument;
        context.Partial = allowPartial && anyReuse && board.Analysis != null && !unresolvedGlobal && !board.DocumentEdited && pending == null && !alternatives.Any();
        if (context.Partial) context.RequiredTopics.AddRange(PartialUpdate.RequiredTopics(board, changedSources));
        context.Metrics.PartialOutput = context.Partial;
        var manifest = new
        {
            board.Title, board.Revision,
            CoordinateFormat = "Ink bounds: [left,top,right,bottom], global canvas coordinates. Source IDs are request-local aliases; return them exactly.",
            ShapeNote = shapes.Count > 0 ? "Ink Shape is an app-computed hint for long straight strokes: underline = straight line below text (emphasis); table_or_grid_line = crosses or touches a perpendicular straight line (table/grid rule or border); line = other long straight stroke (divider, connector, or possibly a strike-through). underline and table_or_grid_line are never strike-throughs." : null,
            OutputMode = context.Partial ? "partial" : "full",
            RequiredTopics = context.Partial ? context.RequiredTopics : null,
            InkNote = context.Metrics.InkOmitted > 0 ? "Ink of unchanged regions is omitted; rely on PreviousStructuredContext for it." : null,
            // 길고 곧은 획에는 모양 힌트를 붙입니다 (v0.8.5). 밑줄·표 선을 취소선으로 오인하지 않게 하기 위함이며, 힌트 없는 획은 이전과 같은 형식입니다.
            Ink = ink.Select(i => shapes.TryGetValue(i.Id, out var shape)
                ? (object)new { Id = A(i.Id), ParentId = i.ParentId == null ? null : A(i.ParentId), Bounds = Box(i), i.Color, Shape = shape }
                : new { Id = A(i.Id), ParentId = i.ParentId == null ? null : A(i.ParentId), Bounds = Box(i), i.Color }),
            Texts = board.Texts.Select(t => new { Id = A(t.Id), t.X, t.Y, t.Width, t.FontSize, t.Text }),
            PreviousStructuredContext = previous,
            CurrentDocument = string.IsNullOrEmpty(board.UserDocument) ? board.Analysis?.Document : board.UserDocument,
            UserEditedDocument = board.DocumentEdited,
            TopicDocuments = board.TopicDocuments.Where(d => d.Edited).Select(d => new { d.Topic, d.Text, d.Archived }),
            AlternativeDocuments = alternatives,
            PendingDocumentProposal = pending
        };
        void AddText(object data) { string text = Json(data); context.Metrics.InputCharacters += text.Length; context.Parts.Add(new { text }); }
        AddText(manifest);
        context.Metrics.HistorySnapshotsOmitted = board.DocumentEdits.Count(e => e.Origin is "user_document" or "history_restore");
        foreach (var (region, hash, reuse) in plan)
        {
            context.Fingerprints[region.Name] = hash;
            AddText(new { Region = region.Name, region.X, region.Y, region.Size, SourceIds = region.SourceIds.Select(A), Image = reuse ? "unchanged; use previous structured context" : "attached" });
            if (reuse) { context.Metrics.ImagesReused++; context.ReusedSourceIds.UnionWith(region.SourceIds); }
            else { context.Parts.Add(new { inlineData = new { mimeType = "image/png", data = Convert.ToBase64String(region.Png) } }); context.Metrics.ImagesSent++; }
        }
        return context;
    }
    private static void RewriteSources(JsonNode? node, Func<string, string> map)
    {
        if (node is JsonObject obj)
            foreach (var p in obj.ToList())
            {
                if (p.Key == "SourceIds" && p.Value is JsonArray array)
                { for (int i = 0; i < array.Count; i++) if (array[i] is JsonValue v && v.TryGetValue<string>(out var id)) array[i] = map(id); }
                else RewriteSources(p.Value, map);
            }
        else if (node is JsonArray list) foreach (var item in list) RewriteSources(item, map);
    }
    public string DecodeResponse(string payload)
    {
        var root = JsonNode.Parse(payload)!;
        if (root["candidates"] is not JsonArray candidates) return payload;
        foreach (var candidate in candidates)
        {
            if (candidate?["finishReason"]?.GetValue<string>() != "STOP") continue;
            if (candidate?["content"]?["parts"] is not JsonArray parts) continue;
            var textParts = parts.OfType<JsonObject>().Where(p => p["thought"]?.GetValue<bool>() != true && p["text"] != null).ToList();
            if (textParts.Count == 0) continue;
            var structured = JsonNode.Parse(string.Concat(textParts.Select(p => p["text"]!.GetValue<string>())));
            // AI가 alias를 대문자·공백과 함께 돌려주는 경우도 같은 원본으로 읽습니다 (v0.8.4).
            RewriteSources(structured, id => DecodeIds.GetValueOrDefault(id.Trim().ToLowerInvariant(), id.Trim()));
            textParts[0]["text"] = structured?.ToJsonString(); foreach (var part in textParts.Skip(1)) part["text"] = "";
        }
        return root.ToJsonString();
    }
    public void ReadUsage(string payload)
    {
        using var json = JsonDocument.Parse(payload);
        if (!json.RootElement.TryGetProperty("usageMetadata", out var usage)) return;
        int? Count(string name) => usage.TryGetProperty(name, out var n) && n.TryGetInt32(out int v) ? v : null;
        Metrics.PromptTokens = Count("promptTokenCount"); Metrics.OutputTokens = Count("candidatesTokenCount"); Metrics.ThoughtTokens = Count("thoughtsTokenCount");
    }
}
