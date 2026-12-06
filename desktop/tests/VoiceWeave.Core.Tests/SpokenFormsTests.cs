using VoiceWeave.Core;

namespace VoiceWeave.Core.Tests;

public class SpokenFormsTests
{
    [Theory]
    [InlineData("thirty days", "30 days")]
    [InlineData("two thousand five hundred dollars", "$2,500")]
    [InlineData("it costs two hundred and fifty dollars", "it costs $250")]
    [InlineData("we need about two hundred users", "we need about 200 users")]
    [InlineData("one hundred percent sure", "100% sure")]
    [InlineData("meet at three pm", "meet at 3 PM")]
    [InlineData("meet at three thirty pm", "meet at 3:30 PM")]
    [InlineData("meet at three P. M. Send it", "meet at 3 PM. Send it")]
    [InlineData("the invoice is for$2500 today", "the invoice is for $2500 today")]
    [InlineData("ninety five thousand rupees", "95,000 rupees")]
    public void WritesNumbersAndAmounts(string spoken, string expected) => Assert.Equal(expected, SpokenForms.Apply(spoken));

    [Theory]
    [InlineData("one of the two")]
    [InlineData("I have two cats")]
    [InlineData("twenty twenty five")]       // two numbers side by side: not safely one value
    [InlineData("one two three")]
    [InlineData("a hundred reasons")]
    [InlineData("a million people")]
    public void LeavesAmbiguousNumbersAlone(string spoken) => Assert.Equal(spoken, SpokenForms.Apply(spoken));

    [Theory]
    [InlineData("email me at emily dot carter at example dot com", "email me at emily.carter@example.com")]
    [InlineData("go to github dot com slash openai", "go to github.com/openai")]
    [InlineData("open config dot json", "open config.json")]
    [InlineData("it is at the office at nine", "it is at the office at nine")]
    public void WritesAddressesAndFiles(string spoken, string expected) => Assert.Equal(expected, SpokenForms.Apply(spoken));

    [Theory]
    [InlineData("Can you check the build.", "Can you check the build?")]
    [InlineData("can you check the build", "can you check the build?")]
    [InlineData("How long does it take", "How long does it take?")]
    [InlineData("What is the plan. We start Monday.", "What is the plan? We start Monday.")]
    [InlineData("What we need is a plan.", "What we need is a plan.")]
    [InlineData("I can you know do it.", "I can you know do it.")]
    public void QuestionMarks(string spoken, string expected) => Assert.Equal(expected, SpokenForms.Apply(spoken));

    [Fact]
    public void ModelIsNoLongerNeededForNumbersOrQuestions()
    {
        foreach (var s in new[] { "meet at three pm", "pay two thousand dollars", "can you check the build", "email me at a dot b at c dot com" })
            Assert.False(CleanupGate.NeedsModel(SpokenForms.Apply(s)), s);
        Assert.True(CleanupGate.NeedsModel("we should you know leave"));
        Assert.True(CleanupGate.NeedsModel("send it to john no wait to maria"));
    }
}
