using VoiceWeave.Engine;
using Xunit;

namespace VoiceWeave.Engine.Tests;

public class CleanupOffTests
{
    private sealed class Boom : ICleaner
    {
        public string Clean(string text, Tone tone) => throw new InvalidOperationException("model must not run");
        public void Dispose() { }
    }

    [Fact]
    public void ModelOffStillAppliesRulesAndNeverCallsTheModel()
    {
        var service = new CleanupService(new Boom()) { UseModel = () => false };
        var result = service.Run("we meet at three thirty pm you know for two hundred dollars", Tone.Casual, Array.Empty<string>());
        Assert.Contains("3:30 PM", result);
        Assert.Contains("$200", result);
        Assert.Contains("you know", result);
    }

    [Fact]
    public void PackWithoutCleanupModelOmitsThatFile()
    {
        var with = LanguagePacks.For(Language.English, false, true).Files;
        var without = LanguagePacks.For(Language.English, false, false).Files;
        Assert.Contains(LlamaCleaner.File, with);
        Assert.DoesNotContain(LlamaCleaner.File, without);
        Assert.Equal(with.Count - 1, without.Count);
        Assert.DoesNotContain(LlamaCleaner.File, LanguagePacks.For(Language.English, true, false).Files);
    }
}
