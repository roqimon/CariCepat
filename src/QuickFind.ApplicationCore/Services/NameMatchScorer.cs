using System;
using System.Collections.Generic;
using System.IO;

namespace QuickFind.ApplicationCore.Services;

/// <summary>
/// Relevance scoring for filename matches, shared by the Everything and the native provider so
/// both rank a query the same way. An exact name beats a whole-word hit, a whole-word hit beats
/// "KMA" inside "isWeakMap.js", and hits inside build/dependency trees (node_modules, .git, obj,
/// bin, Temp, recycle bin) sink to the bottom.
/// </summary>
public static class NameMatchScorer
{
    /// <summary>Base score for a substring hit; kept for callers that only need the threshold.</summary>
    public const int SubstringScore = 110;

    private static readonly string[] NoiseSegments =
    {
        "\\node_modules\\",
        "\\.git\\",
        "\\obj\\",
        "\\bin\\",
        "\\.vscode\\",
        "\\dist\\",
        "\\appdata\\local\\temp\\",
        "$recycle.bin",
    };

    /// <summary>System-managed trees whose files are almost never what the user typed.</summary>
    private static readonly string[] SystemSegments =
    {
        "\\windows\\",
        "\\windowsapps",
        "\\winsxs",
        "\\programdata\\",
    };

    public static bool MatchesAllTokens(string name, IReadOnlyList<string> tokens)
    {
        for (int i = 0; i < tokens.Count; i++)
        {
            if (name.IndexOf(tokens[i], StringComparison.OrdinalIgnoreCase) < 0) return false;
        }
        return true;
    }

    /// <summary>
    /// Score one clause against one name. Returns 0 when the name does not contain all tokens.
    /// </summary>
    public static int Score(string name, string fullPath, IReadOnlyList<string> tokens, string clauseRaw, bool isDirectory)
    {
        if (name.Length == 0 || !MatchesAllTokens(name, tokens)) return 0;

        string trimmedClause = (clauseRaw ?? string.Empty).Trim();
        string nameWithoutExt = Path.GetFileNameWithoutExtension(name);
        int score = 40;

        if (trimmedClause.Length > 0 && nameWithoutExt.Equals(trimmedClause, StringComparison.OrdinalIgnoreCase))
            score = 200;
        else if (trimmedClause.Length > 0 && name.Equals(trimmedClause, StringComparison.OrdinalIgnoreCase))
            score = 190;
        else if (trimmedClause.Length > 0 && IsWholeWordMatch(name, trimmedClause))
            score = 150;
        else if (trimmedClause.Length > 0 && name.StartsWith(trimmedClause, StringComparison.OrdinalIgnoreCase))
            score = 130;
        else if (trimmedClause.Length > 0 && name.IndexOf(trimmedClause, StringComparison.OrdinalIgnoreCase) >= 0)
            score = SubstringScore;
        else if (tokens.Count > 0 && name.StartsWith(tokens[0], StringComparison.OrdinalIgnoreCase))
            score = 80;
        else if (isDirectory)
            score = 55;

        // Penalise long names so a short, on-target name outranks a longer incidental match.
        score -= Math.Min(30, name.Length / 4);
        score -= PathNoisePenalty(fullPath, isDirectory);

        return Math.Max(1, score);
    }

    /// <summary>
    /// Penalty for hits inside dependency, build or scratch trees, and for very deep paths.
    /// A "KMA" document in a project folder must not be outranked by a symbol in node_modules.
    /// </summary>
    public static int PathNoisePenalty(string fullPath, bool isDirectory)
    {
        if (string.IsNullOrEmpty(fullPath)) return 0;

        int penalty = 0;
        foreach (string segment in NoiseSegments)
        {
            if (fullPath.Contains(segment, StringComparison.OrdinalIgnoreCase))
            {
                penalty += 80;
                break;
            }
        }

        foreach (string segment in SystemSegments)
        {
            if (fullPath.Contains(segment, StringComparison.OrdinalIgnoreCase))
            {
                penalty += 45;
                break;
            }
        }

        int depth = 0;
        foreach (char c in fullPath)
        {
            if (c == '\\' || c == '/') depth++;
        }
        if (depth > 6) penalty += 15;

        return penalty;
    }

    public static bool IsWholeWordMatch(string text, string word)
    {
        int idx = 0;
        while ((idx = text.IndexOf(word, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            bool startOk = idx == 0 || !char.IsLetterOrDigit(text[idx - 1]);
            int endIdx = idx + word.Length;
            bool endOk = endIdx == text.Length || !char.IsLetterOrDigit(text[endIdx]);
            if (startOk && endOk) return true;
            idx += word.Length;
        }
        return false;
    }

    /// <summary>Splits a clause into whitespace tokens, the unit the providers match on.</summary>
    public static string[] Tokenize(string clause)
    {
        return (clause ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }
}
