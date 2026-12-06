using System.Text.RegularExpressions;
using VoiceWeave.Engine;

namespace VoiceWeave.Engine.Tests;

public class CleanupServiceTests
{
    private sealed class FakeCleaner(Func<string, string> f) : ICleaner
    {
        public int Calls;
        public string Clean(string text, Tone tone) { Calls++; return f(text); }
        public void Dispose() { }
    }

    private static readonly IReadOnlyList<string> None = Array.Empty<string>();

    [Theory]
    [InlineData(Tone.Casual, "tone: casual\ntext: hello there\nout:\n")]
    [InlineData(Tone.Formal, "tone: formal\ntext: hello there\nout:\n")]
    [InlineData(Tone.VeryCasual, "tone: very casual\ntext: hello there\nout:\n")]
    public void Prompt_MatchesModelCard(Tone tone, string expected) =>
        Assert.Equal(expected, LlamaCleaner.BuildPrompt("hello there", tone));

    [Fact]
    public void CleanText_SkipsTheModel()
    {
        var c = new FakeCleaner(_ => "should not be used");
        var svc = new CleanupService(c);
        Assert.Equal("Please review the pull request.", svc.Run("Please review the pull request.", Tone.Casual, None));
        Assert.Equal(0, c.Calls);
    }

    [Fact]
    public void NoisyText_UsesModelOutput()
    {
        var c = new FakeCleaner(_ => "Send the report to Maria by Friday.");
        var svc = new CleanupService(c);
        Assert.Equal("Send the report to Maria by Friday.",
            svc.Run("send the report to john no wait to maria by friday", Tone.Casual, None));
        Assert.Equal(1, c.Calls);
    }

    [Fact]
    public void HmmStrippedBeforeTheModelSeesIt()
    {
        string? seen = null;
        var svc = new CleanupService(new FakeCleaner(t => { seen = t; return "I think so."; }));
        svc.Run("Hmm. i think you know so", Tone.Casual, None);
        Assert.Equal("i think you know so", seen);
    }

    [Fact]
    public void ChangedProtectedTerm_FallsBackToInput()
    {
        var svc = new CleanupService(new FakeCleaner(_ => "I'll be near Maupuri at six."));
        var result = svc.Run("i'll be near Myapur at six you know", Tone.Casual, new[] { "Myapur" });
        Assert.Equal("I'll be near Myapur at six you know.", result);
    }

    [Fact]
    public void RunawayOutput_FallsBackToInput()
    {
        var svc = new CleanupService(new FakeCleaner(_ => new string('x', 500)));
        Assert.Equal("Hello you know.", svc.Run("um hello you know", Tone.Casual, None)); // noise stripped, runaway output discarded
    }

    [Fact]
    public void ModelThrows_FallsBackToInput()
    {
        var svc = new CleanupService(new FakeCleaner(_ => throw new InvalidOperationException("boom")));
        Assert.Equal("Hello there friend you know.", svc.Run("hello there uh friend you know", Tone.Casual, None));
    }

    [Fact]
    public void EmptyModelOutput_FallsBackToInput()
    {
        var svc = new CleanupService(new FakeCleaner(_ => "  "));
        Assert.Equal("Send it now you know.", svc.Run("send it uh now you know", Tone.Casual, None));
    }

    [Fact]
    public void NumbersAndQuestions_NeedNoModel()
    {
        var c = new FakeCleaner(_ => "should not be used");
        var svc = new CleanupService(c);
        Assert.Equal("The invoice is $2,500 and due in 30 days.", svc.Run("the invoice is two thousand five hundred dollars and due in thirty days", Tone.Casual, None));
        Assert.Equal("Can you check the build?", svc.Run("can you check the build", Tone.Casual, None));
        Assert.Equal(0, c.Calls);
    }

    private static string LongDictation(int sentences) =>
        string.Join(' ', Enumerable.Range(1, sentences).Select(i => $"Sentence number {i} is about the deployment and the config, you know, for the staging cluster."));

    [Fact]
    public void LongDictation_IsCleanedSentenceBySentence_AndKeptWhole()
    {
        var seen = new List<string>();
        var svc = new CleanupService(new FakeCleaner(t => { seen.Add(t); return t.Replace(", you know,", ""); }));
        var text = LongDictation(40); // about 3,000 characters
        var result = svc.Run(text, Tone.Casual, None);
        Assert.All(seen, s => Assert.True(s.Length <= CleanupService.MaxPieceChars, "piece too long for the model"));
        Assert.Equal(40, seen.Count);
        Assert.StartsWith("Sentence number 1 is", result);
        Assert.EndsWith("number 40 is about the deployment and the config for the staging cluster.", result);
        Assert.DoesNotContain("you know", result);
    }

    [Fact]
    public void CutOffAnswer_KeepsTheRecognisedSentence()
    {
        // The model stopped half way (token limit): the end of the sentence must not be lost.
        var svc = new CleanupService(new FakeCleaner(t => t[..(t.Length / 4)]));
        var sentence = "so the customer is flying in specially to see the new onboarding flow on monday morning you know and we are not ready";
        Assert.Equal("So the customer is flying in specially to see the new onboarding flow on monday morning you know and we are not ready.",
            svc.Run(sentence, Tone.Casual, None));
    }

    [Fact]
    public void ModelHittingItsLimit_KeepsTheRecognisedSentence()
    {
        var svc = new CleanupService(new FakeCleaner(_ => throw new InvalidOperationException("the cleaned text was cut off at the token limit")));
        Assert.Equal("I think you know we should go.", svc.Run("i think you know we should go", Tone.Casual, None));
    }

    [Fact]
    public void OneVeryLongSentence_IsSplitAtCommasAndStitchedBack()
    {
        var clause = "we looked at the staging cluster and the production database and the queue and the cache";
        var sentence = string.Join(", ", Enumerable.Repeat(clause, 8)) + " you know.";
        var svc = new CleanupService(new FakeCleaner(t => t));
        var result = svc.Run(sentence, Tone.Casual, None);
        Assert.Equal(8, Regex.Matches(result, "staging cluster").Count);
        Assert.Single(Regex.Matches(result, @"\."));      // one full stop, at the very end: no sentence breaks invented in the middle
        Assert.EndsWith("you know.", result);
        Assert.StartsWith("We looked", result);
    }
}
