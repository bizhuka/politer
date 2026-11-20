namespace Politer.Core.Ai;

public static class PromptBuilder
{
    public const string DefaultInstruction =
        "Fix grammar, spelling and punctuation, and make the tone polite, warm and professional. " +
        "Keep the meaning, the language and roughly the same length.";

    public static string Build(string instruction, string text, bool hasTokens, bool strictRetry = false, bool boldKeyPhrases = false)
    {
        if (string.IsNullOrWhiteSpace(instruction)) instruction = DefaultInstruction;
        var rules = new List<string>
        {
            "Output ONLY the rewritten text, wrapped in <result> and </result>. No explanations, notes or quotes.",
            boldKeyPhrases
                ? "Make the 1-3 most important phrases (deadlines, requests, decisions) bold by wrapping them in **double asterisks**. Use no other Markdown."
                : "Use plain text without Markdown. Only if the INSTRUCTION asks to bold, highlight or emphasize something, wrap exactly those words in **double asterisks**.",
            "Keep the same language as the TEXT unless the INSTRUCTION asks for a translation.",
            "Keep the paragraph and line-break structure unless the INSTRUCTION requires changing it.",
            "Do not add greetings, sign-offs or new facts unless the INSTRUCTION asks for them.",
            "Do not use any tools.",
        };
        if (hasTokens)
        {
            rules.Insert(1,
                "The TEXT contains markers like ⟦L1⟧…⟦/L1⟧ (link text), ⟦IMG1⟧ (image) and ⟦F1⟧ (field). " +
                "Copy every marker exactly, exactly once and in the same order. Keep each ⟦Ln⟧…⟦/Ln⟧ pair around the words that should stay the link.");
        }
        if (strictRetry)
            rules.Insert(0, "IMPORTANT: your previous answer broke the ⟦…⟧ markers. Every marker from the TEXT must appear unchanged in the same order.");

        return $"""
            You are Politer, a writing assistant inside the user's email client. Rewrite the TEXT according to the INSTRUCTION.
            Rules:
            {string.Join("\n", rules.Select(r => "- " + r))}

            <instruction>
            {instruction.Trim()}
            </instruction>

            <text>
            {text}
            </text>
            """;
    }

    /// <summary>Extracts the rewrite from the model output (works on partial, still-streaming output too).</summary>
    public static string ParseResult(string output)
    {
        string s = output;
        int open = s.IndexOf("<result>", StringComparison.OrdinalIgnoreCase);
        if (open >= 0)
        {
            s = s[(open + "<result>".Length)..];
            int close = s.IndexOf("</result>", StringComparison.OrdinalIgnoreCase);
            if (close >= 0) s = s[..close];
            else
            {
                // Hide a partially streamed closing tag.
                int lt = s.LastIndexOf('<');
                if (lt >= 0 && "</result>".StartsWith(s[lt..], StringComparison.OrdinalIgnoreCase)) s = s[..lt];
            }
        }
        else if (s.TrimStart().StartsWith('<'))
        {
            // Probably the start of "<result>" still streaming in.
            return "";
        }
        s = s.Trim('\r', '\n');
        if (s.StartsWith("```"))
        {
            int nl = s.IndexOf('\n');
            s = nl >= 0 ? s[(nl + 1)..] : "";
            if (s.EndsWith("```")) s = s[..^3];
        }
        return s.Trim('\r', '\n');
    }
}
