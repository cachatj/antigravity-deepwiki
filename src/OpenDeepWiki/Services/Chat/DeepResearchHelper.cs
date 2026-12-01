using System.Text;

namespace OpenDeepWiki.Services.Chat;

/// <summary>
/// Helpers and prompt builders for structured multi-iteration Deep Research chat mode.
/// Keeps continuation turns anchored to the current user research question so multi-round
/// investigations never drift back to earlier turns in the conversation.
/// </summary>
public static class DeepResearchHelper
{
    /// <summary>
    /// Exact prompt emitted by clients to advance to the next deep research iteration.
    /// </summary>
    public const string ContinueResearchPrompt = "Continue the research";

    /// <summary>
    /// Maximum number of structured deep research iterations per topic.
    /// </summary>
    public const int MaxResearchIterations = 5;

    /// <summary>
    /// Default standard chat mode identifier.
    /// </summary>
    public const string StandardMode = "standard";

    /// <summary>
    /// Multi-iteration deep research chat mode identifier.
    /// </summary>
    public const string DeepResearchMode = "deep_research";

    /// <summary>
    /// Returns true when the requested chat mode selects deep research.
    /// </summary>
    public static bool IsDeepResearchMode(string? mode)
    {
        return !string.IsNullOrWhiteSpace(mode)
            && string.Equals(mode.Trim(), DeepResearchMode, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Clamps the requested iteration index into the valid inclusive range [1, maxIterations].
    /// </summary>
    public static int NormalizeIteration(int iteration, int maxIterations = MaxResearchIterations)
    {
        var effectiveMax = maxIterations > 0 ? maxIterations : MaxResearchIterations;
        if (iteration < 1)
        {
            return 1;
        }

        return iteration > effectiveMax ? effectiveMax : iteration;
    }

    /// <summary>
    /// Returns whether <paramref name="content"/> matches the continuation prompt
    /// (case-insensitive, ignoring surrounding whitespace).
    /// </summary>
    public static bool IsContinueResearchPrompt(string? content)
    {
        return !string.IsNullOrWhiteSpace(content)
            && string.Equals(content.Trim(), ContinueResearchPrompt, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Finds the current research topic by scanning messages in reverse order and returning
    /// the most recent non-empty user message that is not a continuation prompt.
    /// </summary>
    public static string? GetLatestResearchTopic(IEnumerable<ChatMessageDto>? messages)
    {
        if (messages == null)
        {
            return null;
        }

        var list = messages as IList<ChatMessageDto> ?? messages.ToList();
        for (var i = list.Count - 1; i >= 0; i--)
        {
            var message = list[i];
            if (message == null)
            {
                continue;
            }

            if (!string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (IsContinueResearchPrompt(message.Content))
            {
                continue;
            }

            var topic = message.Content?.Trim();
            if (!string.IsNullOrEmpty(topic))
            {
                return topic;
            }
        }

        return null;
    }

    /// <summary>
    /// Builds the structured phase-specific system prompt addendum for a Deep Research round.
    /// </summary>
    public static string BuildDeepResearchSystemAddendum(
        string topic,
        int iteration,
        int maxIterations = MaxResearchIterations)
    {
        var effectiveMax = maxIterations > 0 ? maxIterations : MaxResearchIterations;
        var currentIteration = NormalizeIteration(iteration, effectiveMax);
        var effectiveTopic = string.IsNullOrWhiteSpace(topic)
            ? "the user's latest question"
            : topic.Trim();

        var isFirstIteration = currentIteration == 1 && effectiveMax > 1;
        var isFinalIteration = currentIteration >= effectiveMax;

        var sb = new StringBuilder();
        sb.AppendLine("<deep_research>");
        sb.AppendLine("MODE: Structured Multi-Iteration Deep Research");
        sb.AppendLine($"ANCHORED RESEARCH TOPIC: {effectiveTopic}");
        sb.AppendLine($"CURRENT ROUND: {currentIteration} of {effectiveMax}");
        sb.AppendLine();
        sb.AppendLine("TOPIC ANCHORING RULES:");
        sb.AppendLine("- Stay STRICTLY focused on the ANCHORED RESEARCH TOPIC above across every round.");
        sb.AppendLine("- Do NOT drift back to unrelated earlier turns in the conversation history.");
        sb.AppendLine($"- When the user message is \"{ContinueResearchPrompt}\", treat it as a continuation of the ANCHORED RESEARCH TOPIC.");
        sb.AppendLine($"- NEVER reply with only \"{ContinueResearchPrompt}\"; always deliver substantive, tool-grounded analysis.");
        sb.AppendLine("- Cite concrete file paths, line numbers, symbols, and documentation paths for all technical claims.");
        sb.AppendLine();

        if (isFirstIteration)
        {
            sb.AppendLine("PHASE: Round 1 — Research Plan & Initial Investigation");
            sb.AppendLine("- Begin your response with the exact heading: ## Research Plan");
            sb.AppendLine("- Decompose the anchored topic into concrete sub-questions, components, and execution paths to inspect.");
            sb.AppendLine("- Proactively use ReadDoc, ListFiles, Grep, and ReadFile to gather initial evidence from the repository.");
            sb.AppendLine("- Present grounded initial findings with specific file/documentation citations.");
            sb.AppendLine("- End your response with the exact heading: ## Next Steps");
            sb.AppendLine("- Under ## Next Steps, list the specific open questions, files, and edge cases to investigate in the next round.");
            sb.AppendLine("- Do NOT write a final conclusion yet; this round establishes the plan and initial findings.");
        }
        else if (isFinalIteration)
        {
            sb.AppendLine($"PHASE: Final Round ({currentIteration} of {effectiveMax}) — Comprehensive Final Conclusion");
            sb.AppendLine("- Begin your response with the exact heading: ## Final Conclusion");
            sb.AppendLine("- Carefully review all findings from prior research rounds in the conversation history.");
            sb.AppendLine("- Perform any final verification reads needed so every key claim is verified against source code or docs.");
            sb.AppendLine("- Synthesize all rounds into a complete, cohesive, definitive answer directly addressing the anchored topic.");
            sb.AppendLine("- Include grounded citations (file paths, line numbers, doc paths), key architectural insights, edge cases, and actionable recommendations.");
            sb.AppendLine("- Do NOT leave open ## Next Steps; this round concludes the deep research investigation.");
        }
        else
        {
            sb.AppendLine($"PHASE: Round {currentIteration} of {effectiveMax} — Focused Deep Dive");
            sb.AppendLine($"- Begin your response with the exact heading: ## Research Update {currentIteration}");
            sb.AppendLine("- Review prior rounds carefully and avoid repeating information already established.");
            sb.AppendLine("- Investigate the unresolved angles from the previous round: trace implementation details, data flow, callers/callees, error handling, and edge cases using tools.");
            sb.AppendLine("- Cross-check documentation claims against actual source code and note any discrepancies.");
            if (currentIteration == effectiveMax - 1)
            {
                sb.AppendLine("- End with ## Next Steps summarizing the final remaining verification points before the final synthesis round (or conclude early with ## Final Conclusion if no open questions remain).");
            }
            else
            {
                sb.AppendLine("- End with ## Next Steps identifying the specific remaining gaps for the next round (or conclude early with ## Final Conclusion if the topic is already completely answered).");
            }
        }

        sb.AppendLine("</deep_research>");
        return sb.ToString();
    }
}
