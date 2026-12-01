using System.Text.Json;
using OpenDeepWiki.Services.Chat;
using Xunit;

namespace OpenDeepWiki.Tests.Chat;

public class DeepResearchHelperTests
{
    [Theory]
    [InlineData("Continue the research", true)]
    [InlineData("continue the research", true)]
    [InlineData("  CONTINUE THE RESEARCH  ", true)]
    [InlineData("Continue the research.", false)]
    [InlineData("Continue the research on authentication", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    public void IsContinueResearchPrompt_DetectsCanonicalContinuationPrompt(string? input, bool expected)
    {
        Assert.Equal(expected, DeepResearchHelper.IsContinueResearchPrompt(input));
    }

    [Theory]
    [InlineData("deep_research", true)]
    [InlineData("DEEP_RESEARCH", true)]
    [InlineData("  deep_research ", true)]
    [InlineData("standard", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("other", false)]
    public void IsDeepResearchMode_DetectsDeepResearchMode(string? mode, bool expected)
    {
        Assert.Equal(expected, DeepResearchHelper.IsDeepResearchMode(mode));
    }

    [Theory]
    [InlineData(-2, 5, 1)]
    [InlineData(0, 5, 1)]
    [InlineData(1, 5, 1)]
    [InlineData(3, 5, 3)]
    [InlineData(5, 5, 5)]
    [InlineData(9, 5, 5)]
    [InlineData(2, 0, 2)]
    public void NormalizeIteration_ClampsToValidBounds(int iteration, int maxIterations, int expected)
    {
        Assert.Equal(expected, DeepResearchHelper.NormalizeIteration(iteration, maxIterations));
    }

    [Fact]
    public void GetLatestResearchTopic_AnchorsToCurrentQuestionAcrossMultiTurnConversation()
    {
        var messages = new List<ChatMessageDto>
        {
            new() { Role = "user", Content = "How is the database configured?" },
            new() { Role = "assistant", Content = "It uses EF Core with SQLite or PostgreSQL." },
            new() { Role = "user", Content = "How does wiki generation stream updates?" },
            new() { Role = "assistant", Content = "## Research Plan\nInvestigating wiki generation..." },
            new() { Role = "user", Content = DeepResearchHelper.ContinueResearchPrompt },
            new() { Role = "assistant", Content = "## Research Update 2\nChecking SSE handlers..." },
            new() { Role = "user", Content = "  continue the research  " }
        };

        var topic = DeepResearchHelper.GetLatestResearchTopic(messages);

        Assert.Equal("How does wiki generation stream updates?", topic);
    }

    [Fact]
    public void GetLatestResearchTopic_SkipsBlankAndNonUserMessages()
    {
        var messages = new List<ChatMessageDto>
        {
            new() { Role = "user", Content = "  Explain the caching layer  " },
            new() { Role = "tool", Content = "Tool output text" },
            new() { Role = "assistant", Content = "Assistant reply" },
            new() { Role = "user", Content = "   " },
            new() { Role = "user", Content = DeepResearchHelper.ContinueResearchPrompt }
        };

        var topic = DeepResearchHelper.GetLatestResearchTopic(messages);

        Assert.Equal("Explain the caching layer", topic);
    }

    [Fact]
    public void GetLatestResearchTopic_ReturnsNullWhenNoTopicExists()
    {
        Assert.Null(DeepResearchHelper.GetLatestResearchTopic(null));
        Assert.Null(DeepResearchHelper.GetLatestResearchTopic(Array.Empty<ChatMessageDto>()));
        Assert.Null(DeepResearchHelper.GetLatestResearchTopic(new[]
        {
            new ChatMessageDto { Role = "assistant", Content = "Hello" },
            new ChatMessageDto { Role = "user", Content = DeepResearchHelper.ContinueResearchPrompt }
        }));
    }

    [Fact]
    public void BuildDeepResearchSystemAddendum_Iteration1_GeneratesResearchPlanPhase()
    {
        var addendum = DeepResearchHelper.BuildDeepResearchSystemAddendum(
            "How does authentication work?",
            iteration: 1,
            maxIterations: 5);

        Assert.Contains("ANCHORED RESEARCH TOPIC: How does authentication work?", addendum);
        Assert.Contains("CURRENT ROUND: 1 of 5", addendum);
        Assert.Contains("## Research Plan", addendum);
        Assert.Contains("## Next Steps", addendum);
        Assert.Contains("Do NOT write a final conclusion yet", addendum);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void BuildDeepResearchSystemAddendum_IntermediateIterations_GenerateFocusedDeepDivePhase(int iteration)
    {
        var addendum = DeepResearchHelper.BuildDeepResearchSystemAddendum(
            "Trace the SSE streaming pipeline",
            iteration: iteration,
            maxIterations: 5);

        Assert.Contains("ANCHORED RESEARCH TOPIC: Trace the SSE streaming pipeline", addendum);
        Assert.Contains($"CURRENT ROUND: {iteration} of 5", addendum);
        Assert.Contains($"## Research Update {iteration}", addendum);
        Assert.Contains("avoid repeating", addendum);
        Assert.Contains("## Next Steps", addendum);
    }

    [Fact]
    public void BuildDeepResearchSystemAddendum_FinalIteration_GeneratesFinalConclusionPhase()
    {
        var addendum = DeepResearchHelper.BuildDeepResearchSystemAddendum(
            "Trace the SSE streaming pipeline",
            iteration: 5,
            maxIterations: 5);

        Assert.Contains("ANCHORED RESEARCH TOPIC: Trace the SSE streaming pipeline", addendum);
        Assert.Contains("CURRENT ROUND: 5 of 5", addendum);
        Assert.Contains("## Final Conclusion", addendum);
        Assert.Contains("Synthesize all rounds", addendum);
        Assert.Contains("Do NOT leave open ## Next Steps", addendum);
    }

    [Fact]
    public void BuildDeepResearchSystemAddendum_ClampsOutOfRangeIterationsAndBlankTopic()
    {
        var first = DeepResearchHelper.BuildDeepResearchSystemAddendum("   ", iteration: 0, maxIterations: 5);
        Assert.Contains("CURRENT ROUND: 1 of 5", first);
        Assert.Contains("## Research Plan", first);
        Assert.Contains("the user's latest question", first);

        var final = DeepResearchHelper.BuildDeepResearchSystemAddendum("Topic X", iteration: 99, maxIterations: 5);
        Assert.Contains("CURRENT ROUND: 5 of 5", final);
        Assert.Contains("## Final Conclusion", final);
    }

    [Fact]
    public void ChatRequest_LegacyPayloadWithoutDeepResearchFields_DefaultsToStandardMode()
    {
        const string legacyJson = """
        {
          "messages": [{ "role": "user", "content": "Hello" }],
          "modelId": "gpt-4o",
          "context": { "owner": "org", "repo": "repo" }
        }
        """;

        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var request = JsonSerializer.Deserialize<ChatRequest>(legacyJson, options);

        Assert.NotNull(request);
        Assert.Equal(DeepResearchHelper.StandardMode, request!.Mode);
        Assert.Equal(1, request.ResearchIteration);
        Assert.False(DeepResearchHelper.IsDeepResearchMode(request.Mode));
    }

    [Fact]
    public void ResearchStageEvent_SerializesExpectedCamelCaseSsePayload()
    {
        var sseEvent = new SSEEvent
        {
            Type = SSEEventType.ResearchStage,
            Data = new ResearchStageEventDto
            {
                Iteration = 2,
                MaxIterations = DeepResearchHelper.MaxResearchIterations,
                Topic = "How does indexing work?",
                IsFinal = false
            }
        };

        var json = JsonSerializer.Serialize(
            new { type = sseEvent.Type, data = sseEvent.Data },
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("research_stage", doc.RootElement.GetProperty("type").GetString());
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal(2, data.GetProperty("iteration").GetInt32());
        Assert.Equal(5, data.GetProperty("maxIterations").GetInt32());
        Assert.Equal("How does indexing work?", data.GetProperty("topic").GetString());
        Assert.False(data.GetProperty("isFinal").GetBoolean());
    }
}
