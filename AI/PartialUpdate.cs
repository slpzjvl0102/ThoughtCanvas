namespace ThoughtCanvas;

// 부분 갱신 (v0.8.1): 바뀐 구역과 관련된 Topic만 AI가 다시 쓰고, 나머지 Topic의 Ideas·문서 Section·검증 항목은
// 이전 결과를 그대로 둡니다. 비용 대부분을 차지하는 output(전체 문서 재작성)을 줄이기 위한 것입니다.
// 조건이 맞지 않거나 AI 응답이 규칙을 어기면 PartialMergeException을 던지고, AiService가 전체 출력으로 한 번 다시 요청합니다.
public class DocumentSection
{
    public string Topic { get; set; } = "";
    public string Markdown { get; set; } = "";
}
public class PartialAnalysis
{
    public List<string> ChangedTopics { get; set; } = [];
    public List<string> RemovedTopics { get; set; } = [];
    public List<DocumentSection> DocumentSections { get; set; } = [];
    public string ArchivedDocument { get; set; } = "";
    public List<Idea> Ideas { get; set; } = [];
    public List<ReviewItem> Reviews { get; set; } = [];
}
// InvalidDataException은 sealed라 Exception에서 파생합니다. AiService.Analyze가 잡아 전체 출력으로 다시 요청합니다.
public class PartialMergeException(string message) : Exception(message);

public static class PartialUpdate
{
    public const string Instructions = """
        PARTIAL OUTPUT MODE (manifest OutputMode = "partial"): only regions with Image "attached" changed since the previous analysis. Rewrite only affected Topics; the app keeps every other Topic exactly as before.
        ChangedTopics: every Topic in RequiredTopics that still has content, plus any Topic that receives new, moved or reclassified content. RemovedTopics: Topics whose content no longer exists. Use the exact existing Topic labels from PreviousStructuredContext; a new Topic gets a new label.
        For each Topic in ChangedTopics return ALL of its Ideas (complete, including unchanged Ideas of that Topic) and exactly one DocumentSections entry whose Markdown starts with '## <Topic>' and holds that Topic's complete section (a Topic with only cancelled_or_deferred Ideas needs no section).
        Never return Ideas or sections of Topics not listed in ChangedTopics, and never reuse their Idea Ids. Moving content between Topics requires listing both Topics.
        Return Reviews only about changed Topics; unresolved reviews of other Topics are kept by the app. ArchivedDocument must still be the COMPLETE archived document.
        """;

    public static string Norm(string? topic) => string.Join(' ', (topic ?? "").Replace("**", "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    public static string BaseDocument(Board board) => string.IsNullOrEmpty(board.UserDocument) ? board.Analysis?.Document ?? "" : board.UserDocument;

    // 바뀐 구역에 원본이 있거나 원본이 지워진 Idea의 Topic은 반드시 다시 써야 합니다.
    public static List<string> RequiredTopics(Board board, ISet<string> changedSources)
    {
        var present = board.AllSourceIds();
        return (board.Analysis?.Ideas ?? []).Where(i => i.SourceIds.Any(changedSources.Contains)
                || i.Status != "cancelled_or_deferred" && i.SourceIds.Any(id => !present.Contains(id)))
            .Select(i => i.Topic).Distinct().ToList();
    }

    public static AnalysisResult Merge(PartialAnalysis partial, Board snapshot, IReadOnlyCollection<string> required, out HashSet<Idea> retained)
    {
        var previous = snapshot.Analysis ?? throw new PartialMergeException("이전 AI 정리가 없어 부분 갱신을 할 수 없습니다.");
        var changed = partial.ChangedTopics.Select(Norm).Where(t => t.Length > 0).ToHashSet();
        var removed = partial.RemovedTopics.Select(Norm).Where(t => t.Length > 0).ToHashSet();
        if (required.Any(t => !changed.Contains(Norm(t)) && !removed.Contains(Norm(t))))
            throw new PartialMergeException("부분 갱신 응답에 바뀐 구역의 Topic이 빠졌습니다.");
        if (partial.Ideas.Any(i => !changed.Contains(Norm(i.Topic))) || partial.DocumentSections.Any(s => !changed.Contains(Norm(s.Topic))))
            throw new PartialMergeException("부분 갱신 응답에 바꾸지 않는다고 한 Topic의 내용이 있습니다.");
        var withSection = partial.DocumentSections.Select(s => Norm(s.Topic)).ToHashSet();
        if (partial.Ideas.Where(i => i.Status != "cancelled_or_deferred").Any(i => !withSection.Contains(Norm(i.Topic))))
            throw new PartialMergeException("부분 갱신 응답에 바뀐 Topic의 문서 Section이 없습니다.");

        bool Touched(string topic) => changed.Contains(Norm(topic)) || removed.Contains(Norm(topic));
        retained = previous.Ideas.Where(i => !Touched(i.Topic)).Select(DataJson.Clone).ToHashSet();
        var keptIds = retained.Select(i => i.Id).ToHashSet();
        if (partial.Ideas.Any(i => keptIds.Contains(i.Id))) throw new PartialMergeException("부분 갱신 응답이 유지되는 Idea의 ID를 다시 썼습니다.");

        var keptSources = retained.SelectMany(i => i.SourceIds).ToHashSet(); var present = snapshot.AllSourceIds();
        var reviews = partial.Reviews.ToList();
        foreach (var review in previous.Reviews.Where(r => !r.Resolved && r.SourceIds.Count > 0 && r.SourceIds.All(id => keptSources.Contains(id) && present.Contains(id))))
            if (!reviews.Any(r => r.Question == review.Question)) reviews.Add(DataJson.Clone(review));
        return new AnalysisResult
        {
            Document = MergeDocument(BaseDocument(snapshot), partial.DocumentSections, changed, removed),
            ArchivedDocument = partial.ArchivedDocument,
            Ideas = [.. retained, .. partial.Ideas],
            Reviews = reviews
        };
    }

    // '## ' 제목 기준으로 Section을 나눠 바뀐 Topic만 교체하고, 지워진 Topic은 빼고, 새 Topic은 뒤에 붙입니다.
    public static string MergeDocument(string current, List<DocumentSection> sections, ISet<string> changed, ISet<string> removed)
    {
        var blocks = new List<(string? Topic, List<string> Lines)> { (null, []) };
        foreach (var line in current.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.StartsWith("## ", StringComparison.Ordinal)) blocks.Add((Norm(line[3..]), [line]));
            else blocks[^1].Lines.Add(line);
        }
        string Section(DocumentSection s)
        {
            string text = s.Markdown.Replace("\r\n", "\n").Trim();
            return text.StartsWith("## ", StringComparison.Ordinal) ? text : $"## {s.Topic.Trim()}\n{text}";
        }
        var replacement = sections.GroupBy(s => Norm(s.Topic)).ToDictionary(g => g.Key, g => string.Join("\n\n", g.Select(Section)));
        var output = new List<string>(); var used = new HashSet<string>();
        foreach (var (topic, lines) in blocks)
        {
            if (topic != null && replacement.TryGetValue(topic, out var markdown)) { if (used.Add(topic)) output.Add(markdown); continue; }
            if (topic != null && (changed.Contains(topic) || removed.Contains(topic))) continue;
            string text = string.Join("\n", lines).Trim();
            if (text.Length > 0) output.Add(text);
        }
        output.AddRange(replacement.Where(p => !used.Contains(p.Key)).Select(p => p.Value));
        return string.Join("\n\n", output);
    }
}
