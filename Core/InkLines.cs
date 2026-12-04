using System.Windows;

namespace ThoughtCanvas;

/// <summary>
/// AI 정리용 직선 획 모양 힌트 (v0.8.5).
/// 손글씨 밑줄·표 격자선이 글자를 가로지르는 취소선으로 오인되지 않도록, 길고 곧은 획에 모양을 붙여 AI에 함께 보냅니다.
/// - underline: 글자 아래쪽에 그은 가로 직선 (강조)
/// - table_or_grid_line: 수직 방향 직선과 교차·접하는 가로/세로 직선 (표·격자)
/// - line: 그 밖의 긴 직선 (구분선·연결선, 또는 실제 취소선일 수 있음)
/// 판정만 하며 원본 Board는 바꾸지 않습니다.
/// </summary>
public static class InkLines
{
    public const string Underline = "underline", Grid = "table_or_grid_line", Plain = "line";
    // 손글씨 두 글자(약 40~80)보다 긴 획만 직선 후보로 봅니다 (Canvas 좌표).
    public const double MinLength = 80;
    // 직선 판정: 시작-끝 직선에서 가장 먼 점까지 거리 ≤ max(4, 길이 × 8%), 실제 경로 ≤ 직선 거리 × 1.25 (지그재그 낙서 제외)
    public const double MaxBend = 0.08, MaxPathRatio = 1.25;
    // 가로/세로 판정 기울기 (약 20도)
    public const double MaxSlope = 0.36;
    // 수직 직선과 이 거리 안이면 교차로 봅니다 (손으로 그은 표의 끊긴 모서리 포함).
    public const double CrossGap = 12;

    private enum Axis { None, Horizontal, Vertical, Diagonal }
    private sealed record Segment(string Id, Point A, Point B, Axis Axis);

    private static Rect Bounds(InkItem ink)
    {
        double left = double.MaxValue, top = double.MaxValue, right = double.MinValue, bottom = double.MinValue;
        foreach (var p in ink.Points) { left = Math.Min(left, p.X); top = Math.Min(top, p.Y); right = Math.Max(right, p.X); bottom = Math.Max(bottom, p.Y); }
        return new Rect(left, top, right - left, bottom - top);
    }

    private static Segment? Straight(InkItem ink)
    {
        if (ink.Points.Count < 2) return null;
        var a = new Point(ink.Points[0].X, ink.Points[0].Y); var b = new Point(ink.Points[^1].X, ink.Points[^1].Y);
        double chord = (b - a).Length;
        if (chord < MinLength) return null;
        double path = 0, bend = 0;
        for (int i = 0; i < ink.Points.Count; i++)
        {
            var p = new Point(ink.Points[i].X, ink.Points[i].Y);
            if (i > 0) path += (p - new Point(ink.Points[i - 1].X, ink.Points[i - 1].Y)).Length;
            bend = Math.Max(bend, Math.Abs((b.X - a.X) * (a.Y - p.Y) - (a.X - p.X) * (b.Y - a.Y)) / chord);
        }
        if (bend > Math.Max(4, chord * MaxBend) || path > chord * MaxPathRatio) return null;
        double dx = Math.Abs(b.X - a.X), dy = Math.Abs(b.Y - a.Y);
        var axis = dy <= dx * MaxSlope ? Axis.Horizontal : dx <= dy * MaxSlope ? Axis.Vertical : Axis.Diagonal;
        return new Segment(ink.Id, a, b, axis);
    }

    /// <summary>길고 곧은 획의 모양 힌트. 직선이 아니면 결과에 없습니다.</summary>
    public static Dictionary<string, string> Classify(Board board)
    {
        var lines = board.Ink.Select(Straight).OfType<Segment>().ToList();
        var result = new Dictionary<string, string>();
        if (lines.Count == 0) return result;
        var lineIds = lines.Select(l => l.Id).ToHashSet();
        // 글자 상자: 직선이 아닌 획과 Text. 점·짧은 흔적(높이 8 미만)은 위치 비교에서 뺍니다.
        var glyphs = board.Ink.Where(i => i.Points.Count > 0 && !lineIds.Contains(i.Id)).Select(Bounds)
            .Concat(board.Texts.Select(BoardSurface.TextBounds)).Where(r => r.Height >= 8).ToList();
        foreach (var line in lines)
        {
            if (line.Axis is Axis.Horizontal or Axis.Vertical
                && lines.Any(o => o != line && o.Axis is Axis.Horizontal or Axis.Vertical && o.Axis != line.Axis && Distance(line, o) <= CrossGap))
            { result[line.Id] = Grid; continue; }
            result[line.Id] = line.Axis == Axis.Horizontal && IsUnderline(line, glyphs) ? Underline : Plain;
        }
        return result;
    }

    // 가로 직선과 x 범위가 겹치는 가까운 글자들이 모두 직선 위쪽(글자 높이의 75% 아래 지점보다 아래로 선이 지남)에 있으면 밑줄입니다.
    // 글자 한가운데를 지나는 선이 하나라도 있으면 밑줄로 보지 않습니다 (실제 취소선일 수 있음).
    private static bool IsUnderline(Segment line, List<Rect> glyphs)
    {
        double left = Math.Min(line.A.X, line.B.X), right = Math.Max(line.A.X, line.B.X);
        double YAt(double x) => Math.Abs(line.B.X - line.A.X) < 1e-6 ? line.A.Y : line.A.Y + (line.B.Y - line.A.Y) * (Math.Clamp(x, left, right) - line.A.X) / (line.B.X - line.A.X);
        int above = 0;
        foreach (var g in glyphs)
        {
            double overlap = Math.Min(right, g.Right) - Math.Max(left, g.Left);
            if (overlap <= 0 || overlap < g.Width * 0.3) continue;
            double y = YAt(g.Left + g.Width / 2);
            if (g.Top > y + 10 || g.Bottom < y - 80) continue;
            double position = (y - g.Top) / g.Height;
            if (position < 0.75) return false;
            above++;
        }
        return above > 0;
    }

    private static double Distance(Segment s, Segment t)
    {
        if (Intersects(s.A, s.B, t.A, t.B)) return 0;
        return new[] { PointToSegment(s.A, t), PointToSegment(s.B, t), PointToSegment(t.A, s), PointToSegment(t.B, s) }.Min();
    }
    private static double PointToSegment(Point p, Segment s)
    {
        var d = s.B - s.A; double length = d.LengthSquared;
        double k = length == 0 ? 0 : Math.Clamp(((p.X - s.A.X) * d.X + (p.Y - s.A.Y) * d.Y) / length, 0, 1);
        return (p - (s.A + d * k)).Length;
    }
    private static double Cross(Point o, Point a, Point b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
    private static bool Intersects(Point p1, Point p2, Point q1, Point q2)
        => Math.Sign(Cross(p1, p2, q1)) * Math.Sign(Cross(p1, p2, q2)) < 0 && Math.Sign(Cross(q1, q2, p1)) * Math.Sign(Cross(q1, q2, p2)) < 0;
}
