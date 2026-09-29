using OracleSim.Engine;
using Xunit.Abstractions;

namespace OracleSim.Tests;

/// <summary>全レッスンの模範解答を実行し、各手順の採点が合格になることを確かめる。</summary>
public class CurriculumTests
{
    readonly ITestOutputHelper _out;
    public CurriculumTests(ITestOutputHelper output) { _out = output; }

    public static IEnumerable<object[]> LessonIds() => Curriculum.AllLessons.Select(l => new object[] { l.Id });

    static void RunLesson(LabContext lab, Lesson lesson, Action<string> log)
    {
        if (!string.IsNullOrEmpty(lesson.Prepare)) lab.RunScript(lesson.Prepare);
        for (int i = 0; i < lesson.Steps.Count; i++)
        {
            var step = lesson.Steps[i];
            var outputs = lab.RunScript(step.Answer);
            var result = step.Check(lab);
            if (!result.Ok)
            {
                var detail = string.Join("\n", outputs.Select(o => $"[{o.Target}]\n{o.Output}"));
                log($"{lesson.Id} 手順 {i + 1} 不合格: {result.Message}\n{detail}");
            }
            Assert.True(result.Ok, $"{lesson.Id}「{lesson.Title}」手順 {i + 1}: {result.Message}");
        }
    }

    [Theory]
    [MemberData(nameof(LessonIds))]
    public void 各レッスンを単独で最初から実行すると全手順が合格する(string id)
    {
        var lab = new LabContext();
        RunLesson(lab, Curriculum.AllLessons.First(l => l.Id == id), _out.WriteLine);
    }

    [Fact]
    public void 全レッスンを順番に続けて実行しても全手順が合格する()
    {
        var lab = new LabContext();
        foreach (var l in Curriculum.AllLessons) RunLesson(lab, l, _out.WriteLine);
    }

    [Fact]
    public void 教材の形式チェック()
    {
        Assert.Equal(20, Curriculum.AllLessons.Count());
        foreach (var l in Curriculum.AllLessons)
        {
            Assert.False(string.IsNullOrWhiteSpace(l.Intro), l.Id);
            Assert.False(string.IsNullOrWhiteSpace(l.SqlServerNote), l.Id);
            Assert.True(l.Steps.Count >= 5, l.Id);
            foreach (var s in l.Steps)
            {
                Assert.False(string.IsNullOrWhiteSpace(s.Instruction));
                Assert.False(string.IsNullOrWhiteSpace(s.Explanation));
                Assert.NotNull(s.Check);
            }
        }
    }

    [Fact]
    public void 何もしなければ採点は不合格になる()
    {
        // 採点が常に合格にならないこと(空打ちで合格しない)を確認
        var lab = new LabContext();
        var l = Curriculum.AllLessons.First(x => x.Id == "L05");
        lab.RunScript(l.Prepare);
        Assert.False(l.Steps[0].Check(lab).Ok);
        var l16 = Curriculum.AllLessons.First(x => x.Id == "L16");
        Assert.False(l16.Steps[5].Check(lab).Ok);
    }
}
