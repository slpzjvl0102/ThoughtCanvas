using System.Text.Json;
using System.Text.Json.Nodes;
namespace ThoughtCanvas;
public static class OptimizationTests
{
    public static void Run(string root, Action<string, Action> test, Action<bool, string> assert)
    {
        Board Sample() => new() { Title = "토큰 최적화", Revision = 7, UserDocument = "## 퍼즐\n### 규칙\n- 빙판: 함께 이동", Texts = [new() { Id = Guid.NewGuid().ToString(), Text = "빙판: 함께 이동", X = 100, Y = 100 }] };
        string Body(AiRequestContext c) => string.Join("\n", c.Parts.Select(p => JsonSerializer.SerializeToElement(p)).Where(p => p.TryGetProperty("text", out _)).Select(p => p.GetProperty("text").GetString()));
        test("AI 요청: UTF8·짧은 ID·현재 문서 보존·과거 전문 중복 제외", () =>
        {
            var b = Sample(); b.DocumentEdits.Add(new() { Text = "오래된 중복 문서" }); b.DocumentEdits.Add(new() { Origin = "remote_document", Text = "다른 기기 미통합 문서" });
            b.Analysis = new() { ArchivedDocument = "검토 맥락", Ideas = [new() { SourceIds = [b.Texts[0].Id], Context = "원래 목적", Content = "함께 이동" }], Reviews = [new() { Answer = "사용자 답변", Resolved = true }] };
            var c = AiRequestContext.Build(b, ExportService.RenderRegions(b)); string body = Body(c);
            assert(body.Contains("빙판") && !body.Contains("\\u") && !body.Contains(b.Texts[0].Id), "한글 또는 ID 압축 실패");
            assert(!body.Contains("오래된 중복 문서") && body.Contains("다른 기기 미통합 문서") && body.Contains("검토 맥락") && body.Contains("사용자 답변") && body.Contains("원래 목적"), "필요한 맥락 손실");
            assert(b.DocumentEdits.Count == 2 && c.Metrics.HistorySnapshotsOmitted == 1, "로컬 이력 변경");
        });
        test("AI 요청: 이미지 원본 유지·변경/검증/전체 재분석 때 재전송", () =>
        {
            var b = Sample(); var regions = ExportService.RenderRegions(b); var c = AiRequestContext.Build(b, regions);
            var image = JsonSerializer.SerializeToElement(c.Parts[2]);
            assert(Convert.FromBase64String(image.GetProperty("inlineData").GetProperty("data").GetString()!).SequenceEqual(regions[0].Png), "이미지 손실");
            b.Analysis = new() { RegionFingerprints = c.Fingerprints, Ideas = [new() { SourceIds = [b.Texts[0].Id] }] };
            assert(AiRequestContext.Build(b, regions).Metrics.ImagesReused == regions.Count, "변경 없는 이미지 중복 전송");
            assert(AiRequestContext.Build(b, regions, true).Metrics.ImagesSent == regions.Count, "전체 재분석 누락");
            b.Texts[0].Text += " 변경"; assert(AiRequestContext.Build(b, ExportService.RenderRegions(b)).Metrics.ImagesSent > 0, "변경 이미지 생략");
            b.Analysis.Reviews.Add(new() { SourceIds = [b.Texts[0].Id], Answer = "재확인", Resolved = true });
            assert(AiRequestContext.Build(b, regions).Metrics.ImagesSent > 0, "검증 대상 이미지 생략");
        });
        test("AI 응답: Source ID 복원·실측 usage·불완전 응답 보존", () =>
        {
            var b = Sample(); var c = AiRequestContext.Build(b, []);
            string payload = AiRequestContext.Json(new { candidates = new[] { new { finishReason = "STOP", content = new { parts = new[] { new { text = "{\"Ideas\":[{\"Content\":\"s0\",\"SourceIds\":[\"s0\"]}]}" } } } } }, usageMetadata = new { promptTokenCount = 123, candidatesTokenCount = 45, thoughtsTokenCount = 6 } });
            c.ReadUsage(payload); var decoded = JsonNode.Parse(c.DecodeResponse(payload))!;
            var result = JsonNode.Parse(decoded["candidates"]![0]!["content"]!["parts"]![0]!["text"]!.GetValue<string>())!;
            assert(result["Ideas"]![0]!["SourceIds"]![0]!.GetValue<string>() == b.Texts[0].Id && result["Ideas"]![0]!["Content"]!.GetValue<string>() == "s0", "출처 외 본문 치환 오류");
            assert(c.Metrics.PromptTokens == 123 && c.Metrics.ThoughtTokens == 6, "실측 usage 오류");
            c.DecodeResponse("{\"candidates\":[{\"finishReason\":\"MAX_TOKENS\",\"content\":{\"parts\":[{\"text\":\"{\"}]}}]}");
        });
        test("원본 보기: 문서 주제/분류·과거 원본·미연결 별도 표시", () =>
        {
            var b = Sample(); var old = DataJson.Clone(b); old.Revision = 3;
            b.Texts.Add(new() { Id = "new", Text = "미연결", X = 900, Y = 100 });
            b.Analysis = new() { Ideas = [new() { Topic = "퍼즐", Category = "규칙", Content = "함께 이동", SourceIds = [b.Texts[0].Id], SourceRevision = 3 }] };
            var sections = SourceSections.Build(b); assert(sections.Count == 2 && sections[0].Revision == 3 && sections[1].Key == "unmapped", "출처 구조 불일치");
            string export = ExportService.Export(b, root, ExportService.RenderRegions(b), [old]);
            string html = File.ReadAllText(Path.Combine(export, "구역별 보기", "index.html"));
            assert(html.Contains("section_0.png") && html.Contains("unmapped.png") && File.Exists(Path.Combine(export, "구역별 보기", "section_0.png")), "구조별 원본 Export 실패");
            PdfExporter.Export(export, b, ExportService.RenderRegions(b));
            assert(File.Exists(Path.Combine(export, "Canvas-구역.pdf")) && File.Exists(Path.Combine(export, "Canvas-전체격자.pdf")), "문서 구조 PDF 또는 전체 원본 PDF 누락");
            File.Copy(Path.Combine(export, "Canvas-구역.pdf"), Path.Combine(Path.GetDirectoryName(root)!, "v062-sections.pdf"), true);
            File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(root)!, "v062-source-preview.png"), SourceSections.Render(b, [b.Texts[0].Id]));
            old.Texts.Clear(); string missing = ExportService.Export(b, root, ExportService.RenderRegions(b), [old]);
            assert(!File.Exists(Path.Combine(missing, "구역별 보기", "section_0.png")), "없는 과거 원본을 현재 원본으로 대체");
        });
        test("저장 성능: Digest가 이전 계산 방식과 같은 해시", () =>
        {
            static string Legacy(Board b)
            {
                var node = JsonNode.Parse(DataJson.Write(new { b.Title, b.Ink, b.Texts, b.Analysis, b.UserDocument, b.DocumentEdited, b.ProposedDocument, b.DocumentEdits, b.TopicDocuments }))!;
                void Normalize(JsonNode? n)
                {
                    if (n is JsonObject obj) { obj.Remove("SourceRevision"); foreach (var child in obj.ToList()) Normalize(child.Value); }
                    else if (n is JsonArray array) foreach (var child in array) Normalize(child);
                }
                Normalize(node); return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(node.ToJsonString())));
            }
            var b = Sample(); b.Title = "한글 \"따옴표\" <태그> & 😀 \\ 줄\n바꿈";
            b.Ink.Add(new() { Points = [new(0.1, 1e-7, .33f), new(123456.789, -0.5, 1f), new(double.Epsilon, 1.0 / 3, 0f)], Color = "#123456", Width = 2.75 });
            b.Analysis = new() { SourceRevision = 3, Ideas = [new() { Content = "아이디어", SourceIds = ["a"], SourceRevision = 2, Relations = ["r"] }], Reviews = [new() { Question = "확인?" }] };
            b.DocumentEdits.Add(new() { Text = "문서", SourceRevision = 1 }); b.TopicDocuments.Add(new() { Topic = "주제", Text = "본문", ProposedText = null });
            assert(SyncEngine.Digest(b) == Legacy(b) && SyncEngine.Digest(new Board()) == Legacy(new Board()), "Digest 값이 이전 버전과 달라 동기화 충돌 판정이 바뀜");
        });
        test("저장 성능: 자동 저장은 참조되지 않는 복원 지점만 정리", () =>
        {
            var store = new BoardStore(Path.Combine(root, "prune")); var b = Sample(); b.Revision = 1;
            store.Save(b); for (long r = 2; r <= 6; r++) { b.Revision = r; store.Save(b); }
            var evidence = DataJson.Clone(b); evidence.Texts[0].Text = "근거"; long negative = store.StoreEvidence(b.Id, evidence);
            b.Analysis = new() { SourceRevision = 2, Ideas = [new() { SourceIds = [b.Texts[0].Id], SourceRevision = 3 }] }; b.DocumentEdits.Add(new() { SourceRevision = 4 });
            b.Revision = 8; store.SaveCurrent(b);
            bool Has(long r) => store.LoadRevision(b.Id, r) != null;
            assert(Has(2) && Has(3) && Has(4) && Has(8) && Has(negative), "참조 중인 복원 지점 또는 근거 삭제");
            assert(!Has(1) && !Has(5) && !Has(6), "참조되지 않는 자동 저장 복원 지점이 남음");
            assert(store.Load(b.Id)!.Revision == 8 && store.Load(b.Id)!.Texts[0].Text == b.Texts[0].Text, "현재 Board 손상");
            b.Revision = 9; store.SaveCurrent(b); assert(!Has(8) && Has(9) && Has(2), "이전 자동 저장 행 누적");
            var raw = store.Save(b); assert(!raw.Contains("\n") && DataJson.Read<Board>(raw).Texts[0].Text == b.Texts[0].Text, "저장 JSON이 들여쓰기됨 또는 읽기 실패");
        });
        test("저장 공간 정리: 백업 후 미참조 행 삭제·현재 Board 유지", () =>
        {
            string dir = Path.Combine(root, "compact"); var store = new BoardStore(dir);
            var a = Sample(); a.Analysis = new() { SourceRevision = 3 };
            for (long r = 1; r <= 5; r++) { a.Revision = r; a.Ink = [new() { Points = Enumerable.Range(0, 400).Select(i => new ThoughtCanvas.Sample(i, i * 2, .5f)).ToList() }]; store.Save(a); }
            var other = Sample(); other.Id = Guid.NewGuid().ToString("N"); other.Revision = 1; store.Save(other); other.Revision = 2; store.Save(other);
            int before = store.RevisionCount(); string backup = Path.Combine(dir, "backup.sqlite");
            var result = store.Compact(backup);
            assert(result.Removed == 4 && store.RevisionCount() == before - 4, $"삭제 개수 오류: {result.Removed}");
            assert(store.LoadRevision(a.Id, 3) != null && store.LoadRevision(a.Id, 5) != null && store.LoadRevision(a.Id, 1) == null && store.LoadRevision(other.Id, 2) != null, "남겨야 할 행 삭제 또는 미참조 행 유지");
            assert(store.Load(a.Id)!.Revision == 5 && store.Load(other.Id)!.Revision == 2, "현재 Board 손상");
            assert(File.Exists(backup), "백업 파일 없음");
            using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={backup};Mode=ReadOnly")) { c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT count(*) FROM revisions"; assert(Convert.ToInt32(cmd.ExecuteScalar()) == before, "백업에 정리 전 행이 모두 없음"); }
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        });
        var auditPath = Environment.GetEnvironmentVariable("THOUGHTCANVAS_AUDIT_INPUT");
        if (!string.IsNullOrWhiteSpace(auditPath)) test("실제 저장본: 네트워크 없는 전송량 비교", () =>
        {
            var board = DriveFolderService.Read(auditPath).Board;
            var regions = ExportService.RenderRegions(board); var context = AiRequestContext.Build(board, regions);
            // Compare text payload only. Images, schema and system instruction are not included in either count.
            var oldManifest = new { board.Title, board.Revision, Ink = board.Ink.Select(i => new { i.Id, i.ParentId, Bounds = new { X = i.Points.Min(p => p.X), Y = i.Points.Min(p => p.Y), Width = i.Points.Max(p => p.X) - i.Points.Min(p => p.X), Height = i.Points.Max(p => p.Y) - i.Points.Min(p => p.Y) }, i.Color }), board.Texts, PreviousAnalysis = board.Analysis, EditedDocument = board.UserDocument, board.DocumentEdits };
            int oldCharacters = DataJson.Write(oldManifest).Length + regions.Sum(r => DataJson.Write(new { r.Name, r.X, r.Y, r.Size, r.SourceIds }).Length);
            BoardStore.AtomicWrite(Path.Combine(Path.GetDirectoryName(root)!, "v062-request-audit.json"), DataJson.Write(new { Ink = board.Ink.Count, Images = regions.Count, OldTextCharactersApproximate = oldCharacters, NewTextCharacters = context.Metrics.InputCharacters, context.Metrics.HistorySnapshotsOmitted, CurrentDocumentCharacters = board.UserDocument.Length, HistoricalDocumentCharacters = board.DocumentEdits.Sum(e => e.Text.Length), ActualApiCalled = false }));
            assert(context.Metrics.InputCharacters < oldCharacters, "실제 저장본 전송량 감소 실패");
        });
    }
}

