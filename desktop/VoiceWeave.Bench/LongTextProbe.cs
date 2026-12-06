using VoiceWeave.Engine;

/// <summary>Runs long dictated text through the real cleanup model and shows how much of it survives.</summary>
static class LongTextProbe
{
    public static int Run(string[] args)
    {
        using var cleaner = new LlamaCleaner(args[1]);
        var svc = new CleanupService(cleaner);
        var sentences = new[]
        {
            "So the deployment failed on Friday because the config for the staging cluster pointed at the wrong database and nobody noticed until the smoke tests ran at about three pm.",
            "I think we should add a check in the pipeline that compares the environment variables against the template before anything gets released to two hundred users.",
            "Also the invoice for the vendor is two thousand five hundred dollars and it is due in thirty days so please make sure finance has it.",
            "Can you ask Maria whether the new onboarding flow is ready for the demo on Monday morning because the customer is flying in specially to see it.",
            "And finally let's remember to update the documentation so that the next person does not run into the same problem we did.",
        };
        foreach (var n in new[] { 4, 5 })
        {
            var text = string.Join(' ', sentences.Take(n)).ToLowerInvariant().TrimEnd('.');
            var t0 = DateTime.Now;
            var o = svc.Run(text, Tone.Casual, Array.Empty<string>());
            Console.WriteLine($"PROBE n={n} in={text.Length} out={o.Length} {(DateTime.Now - t0).TotalSeconds:F1}s\nPROBE   OUT: {o}");
        }
        return 0;
    }
}
