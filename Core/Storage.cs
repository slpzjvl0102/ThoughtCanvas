using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text;

namespace ThoughtCanvas;

public static class Secrets
{
    public static string Protect(string plain) => string.IsNullOrWhiteSpace(plain) ? "" : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser));
    public static string Unprotect(string encrypted)
    {
        if (string.IsNullOrEmpty(encrypted)) return "";
        return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(encrypted), null, DataProtectionScope.CurrentUser));
    }
}
public static class GeminiCredentials
{
    // Read persisted Windows scopes as well, so an older launcher does not hide a newly set key.
    public static (string Key, string Source) Resolve(Settings settings, Func<string, EnvironmentVariableTarget, string?>? read = null)
    {
        read ??= Environment.GetEnvironmentVariable;
        foreach (var name in new[] { "GEMINI_API_KEY", "GOOGLE_API_KEY" })
            foreach (var scope in new[] { EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine, EnvironmentVariableTarget.Process })
            {
                var value = read(name, scope)?.Trim();
                if (!string.IsNullOrEmpty(value)) return (value, $"{name} ({scope})");
            }
        return (Secrets.Unprotect(settings.ProtectedGeminiApiKey), string.IsNullOrEmpty(settings.ProtectedGeminiApiKey) ? "없음" : "앱에 저장한 Key");
    }
}
public class BoardStore
{
    public string Root { get; }
    private readonly string connectionString;
    public BoardStore(string root)
    {
        Root = root; Directory.CreateDirectory(root);
        connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine(root, "boards.sqlite"), DefaultTimeout = 10 }.ToString();
        using var c = Open(); using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE IF NOT EXISTS boards(id TEXT PRIMARY KEY,title TEXT NOT NULL,json TEXT NOT NULL,modified TEXT NOT NULL); CREATE TABLE IF NOT EXISTS revisions(board_id TEXT NOT NULL,revision INTEGER NOT NULL,json TEXT NOT NULL,PRIMARY KEY(board_id,revision));";
        cmd.ExecuteNonQuery();
        MarkLegacyBackups(c);
    }
    // v0.7.7 이전에 만든 보관용 원본은 표시가 없으므로 제목으로 찾아 한 번만 보관 표시를 합니다.
    // Archived 값이 이미 있는 Board(새 버전이 저장했거나 사용자가 보관 해제한 Board)는 건드리지 않습니다. 내용·Revision은 바꾸지 않습니다.
    public const string MergeBackupMarker = " · 통합 전 보관 ";
    public const string RemoteBackupSuffix = " · 다른 기기 원본 보관";
    public static bool IsBackupTitle(string title) => title.Contains(MergeBackupMarker, StringComparison.Ordinal) || title.EndsWith(RemoteBackupSuffix, StringComparison.Ordinal);
    private static void MarkLegacyBackups(SqliteConnection c)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE boards SET json=json_set(json,'$.Archived',json('true')) WHERE json_type(json,'$.Archived') IS NULL AND (instr(title,$merge)>0 OR substr(title,-length($remote))=$remote)";
        cmd.Parameters.AddWithValue("$merge", MergeBackupMarker); cmd.Parameters.AddWithValue("$remote", RemoteBackupSuffix); cmd.ExecuteNonQuery();
    }
    private SqliteConnection Open() { var c = new SqliteConnection(connectionString); c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "PRAGMA synchronous=FULL;"; cmd.ExecuteNonQuery(); return c; }
    // 복원 지점 (v0.8.0): revisions에는 Board를 저장한 시점의 전체 JSON이 남습니다.
    // 앱이 다시 여는 것은 AI 정리·문서 이력이 가리키는 Revision(SourceRevision)과 음수 근거뿐이므로,
    // 현재 Board를 자동 저장할 때(SaveCurrent)는 그보다 오래되고 아무도 가리키지 않는 행을 지웁니다.
    // 이전에는 저장할 때마다 행이 쌓여 긴 작업 뒤 DB가 수 GB가 되고 저장·목록 조회가 느려졌습니다.
    // 가져오기·통합 같은 다른 저장은 이전처럼 Save()로 모든 행을 남깁니다.
    public string Save(Board board) => Save(board, false);
    public string SaveCurrent(Board board) => Save(board, true);
    private string Save(Board board, bool prune)
    {
        var json = DataJson.WriteCompact(board);
        using var c = Open(); using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO boards VALUES($id,$title,$json,$modified) ON CONFLICT(id) DO UPDATE SET title=excluded.title,json=excluded.json,modified=excluded.modified WHERE json_extract(excluded.json,'$.Revision') >= json_extract(boards.json,'$.Revision'); INSERT OR IGNORE INTO revisions VALUES($id,$revision,$json);";
        cmd.Parameters.AddWithValue("$id", board.Id); cmd.Parameters.AddWithValue("$title", board.Title); cmd.Parameters.AddWithValue("$json", json); cmd.Parameters.AddWithValue("$revision", board.Revision); cmd.Parameters.AddWithValue("$modified", board.ModifiedUtc.ToString("O")); cmd.ExecuteNonQuery();
        if (prune) PruneRevisions(c, tx, board.Id, board.Revision, ReferencedRevisions(board));
        tx.Commit(); return json;
    }
    /// <summary>Board가 근거로 가리키는 과거 Revision (AI 정리·주제·문서 이력).</summary>
    public static HashSet<long> ReferencedRevisions(Board board)
    {
        var set = new HashSet<long>();
        if (board.Analysis != null) { set.Add(board.Analysis.SourceRevision); foreach (var idea in board.Analysis.Ideas) set.Add(idea.SourceRevision); }
        foreach (var edit in board.DocumentEdits) set.Add(edit.SourceRevision);
        return set;
    }
    // before보다 오래되고 참조되지 않는 양수 Revision만 지웁니다. 음수(공동 편집·가져오기 근거)와 현재·이후 Revision은 남깁니다.
    private static int PruneRevisions(SqliteConnection c, SqliteTransaction? tx, string id, long before, HashSet<long> keep)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = tx; cmd.CommandTimeout = 0;
        cmd.CommandText = "DELETE FROM revisions WHERE board_id=$id AND revision>0 AND revision<$before AND revision NOT IN (SELECT value FROM json_each($keep))";
        cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$before", before); cmd.Parameters.AddWithValue("$keep", DataJson.WriteCompact(keep.ToArray()));
        return cmd.ExecuteNonQuery();
    }
    /// <summary>Analyze처럼 나중에 근거로 연결할 시점을 복원 지점으로 남깁니다 (이미 있으면 그대로).</summary>
    public void SaveRevision(Board board)
    {
        using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "INSERT OR IGNORE INTO revisions(board_id,revision,json) VALUES($id,$revision,$json)";
        cmd.Parameters.AddWithValue("$id", board.Id); cmd.Parameters.AddWithValue("$revision", board.Revision); cmd.Parameters.AddWithValue("$json", DataJson.WriteCompact(board)); cmd.ExecuteNonQuery();
    }
    public int RevisionCount()
    {
        using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT count(*) FROM revisions"; return Convert.ToInt32(cmd.ExecuteScalar());
    }
    public string DatabasePath => Path.Combine(Root, "boards.sqlite");
    /// <summary>DB 파일과 WAL을 합친 크기 (byte).</summary>
    public long DatabaseBytes() => new[] { "", "-wal" }.Select(x => new FileInfo(DatabasePath + x)).Where(f => f.Exists).Sum(f => f.Length);
    // 저장 공간 정리 (v0.8.0): backupPath가 있으면 먼저 전체 DB를 그 파일로 복사(VACUUM INTO)한 뒤,
    // 모든 Board에서 참조되지 않는 과거 자동 저장 행을 지우고 파일을 줄입니다(VACUUM). 오래 걸릴 수 있어 백그라운드에서 호출합니다.
    public (int Removed, long BytesBefore, long BytesAfter) Compact(string? backupPath, Action<string>? progress = null)
    {
        long bytesBefore = DatabaseBytes(); int removed = 0;
        using var c = Open();
        void Run(string sql, string? path = null)
        {
            using var cmd = c.CreateCommand(); cmd.CommandTimeout = 0; cmd.CommandText = sql;
            if (path != null) cmd.Parameters.AddWithValue("$path", path);
            cmd.ExecuteNonQuery();
        }
        if (backupPath != null) { progress?.Invoke("정리 전 백업 중"); if (File.Exists(backupPath)) File.Delete(backupPath); Run("VACUUM INTO $path", backupPath); }
        progress?.Invoke("참조되지 않는 자동 저장 기록 삭제 중");
        var boards = new List<(string Id, string Json)>();
        using (var cmd = c.CreateCommand()) { cmd.CommandText = "SELECT id,json FROM boards"; using var r = cmd.ExecuteReader(); while (r.Read()) boards.Add((r.GetString(0), r.GetString(1))); }
        using (var tx = c.BeginTransaction())
        {
            foreach (var (id, json) in boards)
            {
                var board = DataJson.Read<Board>(json);
                removed += PruneRevisions(c, tx, id, board.Revision, ReferencedRevisions(board));
            }
            tx.Commit();
        }
        progress?.Invoke("파일 크기 줄이는 중");
        Run("PRAGMA wal_checkpoint(TRUNCATE);"); Run("VACUUM;"); Run("PRAGMA wal_checkpoint(TRUNCATE);");
        return (removed, bytesBefore, DatabaseBytes());
    }
    public Board? Load(string id)
    {
        using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT json FROM boards WHERE id=$id"; cmd.Parameters.AddWithValue("$id", id);
        var value = cmd.ExecuteScalar() as string; return value == null ? null : DataJson.Read<Board>(value);
    }
    public List<(string Id, string Title)> List()
    {
        using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT id,title FROM boards ORDER BY modified DESC"; using var r = cmd.ExecuteReader();
        var result = new List<(string, string)>(); while (r.Read()) result.Add((r.GetString(0), r.GetString(1))); return result;
    }
    // Board 목록과 보관 여부 (v0.7.7). 순서는 List()와 같습니다.
    public List<(string Id, string Title, bool Archived, DateTime ModifiedUtc)> ListEntries()
    {
        using var c = Open(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id,title,ifnull(json_extract(json,'$.Archived'),0),modified FROM boards ORDER BY modified DESC"; using var r = cmd.ExecuteReader();
        var result = new List<(string, string, bool, DateTime)>();
        while (r.Read()) result.Add((r.GetString(0), r.GetString(1), r.GetInt64(2) != 0, DateTime.TryParse(r.GetString(3), null, System.Globalization.DateTimeStyles.RoundtripKind, out var m) ? m : DateTime.MinValue));
        return result;
    }
    // Board와 모든 복원 지점을 지웁니다. 되돌릴 수 없으므로 호출 전에 사용자 확인을 받습니다.
    public void Delete(string id)
    {
        using var c = Open(); using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM boards WHERE id=$id; DELETE FROM revisions WHERE board_id=$id;"; cmd.Parameters.AddWithValue("$id", id); cmd.ExecuteNonQuery(); tx.Commit();
    }
    // 다른 기기에서 삭제한 Board를 이 기기에서 그 뒤에 고친 경우, 기록을 모두 유지한 채 새 ID의 보관 Board로 옮깁니다.
    public void MoveToArchive(string id, string newId, string title)
    {
        using var c = Open(); using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "UPDATE boards SET id=$new,title=$title,json=json_set(json,'$.Id',$new,'$.Title',$title,'$.Archived',json('true')) WHERE id=$id; UPDATE revisions SET board_id=$new,json=json_set(json,'$.Id',$new) WHERE board_id=$id;";
        cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$new", newId); cmd.Parameters.AddWithValue("$title", title); cmd.ExecuteNonQuery(); tx.Commit();
    }
    // 목록 캐시용 (v0.7.4): Board를 읽지 않고 저장 상태만 확인합니다. 순서는 List()와 같습니다.
    public List<(string Id, string Stamp)> ListStamps()
    {
        using var c = Open(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, ifnull(json_extract(json,'$.Revision'),'') || '|' || length(json) || '|' || ifnull(modified,'') FROM boards ORDER BY modified DESC"; using var r = cmd.ExecuteReader();
        var result = new List<(string, string)>(); while (r.Read()) result.Add((r.GetString(0), r.GetString(1))); return result;
    }
    public Board? LoadRevision(string id, long revision)
    {
        using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT json FROM revisions WHERE board_id=$id AND revision=$revision";
        cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$revision", revision);
        var json = cmd.ExecuteScalar() as string; return json == null ? null : DataJson.Read<Board>(json);
    }
    public long StoreEvidence(string id, Board source)
    {
        var digest = SyncEngine.Digest(source); long revision = -(long)(Convert.ToUInt64(digest[..15], 16) + 1);
        var existing = LoadRevision(id, revision);
        if (existing != null) { if (SyncEngine.Digest(existing) != digest) throw new InvalidDataException("원본 식별 충돌입니다."); return revision; }
        var copy = DataJson.Clone(source); copy.Id = id; copy.Revision = revision;
        using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "INSERT OR IGNORE INTO revisions(board_id,revision,json) VALUES($id,$revision,$json)";
        cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$revision", revision); cmd.Parameters.AddWithValue("$json", DataJson.WriteCompact(copy)); cmd.ExecuteNonQuery(); return revision;
    }
    // 설정 파일이 아직 없으면 이 기기에서 처음 실행한 것입니다 (기존 사용자는 이미 있음)
    public bool HasSettings => File.Exists(Path.Combine(Root, "settings.json"));
    public Settings LoadSettings()
    {
        var settings = File.Exists(Path.Combine(Root, "settings.json")) ? DataJson.Read<Settings>(File.ReadAllText(Path.Combine(Root, "settings.json"))) : new Settings();
        if (settings.MigrateAiProvider()) SaveSettings(settings);
        return settings;
    }
    public void SaveSettings(Settings settings) => AtomicWrite(Path.Combine(Root, "settings.json"), DataJson.Write(settings));
    public static void AtomicWrite(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!); string temp = path + ".tmp";
        File.WriteAllText(temp, text, Encoding.UTF8); File.Move(temp, path, true);
    }
}
