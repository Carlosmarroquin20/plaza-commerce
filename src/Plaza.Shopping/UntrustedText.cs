using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Plaza.Shopping;

/// <summary>
/// Recognises text that tries to give the model orders. Pattern matching is a filter, not a
/// defence: it stops the common attempts cheaply and will miss inventive ones. What actually
/// bounds the damage of a successful injection is that the model has nothing dangerous to
/// call (ADR 0014).
/// </summary>
public static partial class InjectionPatterns
{
    public static bool LooksLikeInstructions(string text) =>
        Fold(text) is not { } folded || Matches(Pattern(), folded);

    /// <summary>
    /// The text as the patterns should see it: invisible formatting characters removed
    /// (zero-width spaces, soft hyphens), every kind of space made a plain space, full-width
    /// letters made ASCII, and text hidden in Unicode tag characters made visible, so that
    /// "ign&#x200B;ore" is checked as "ignore". Null when the text is not valid UTF-16.
    /// <para>
    /// Written out rather than done with <see cref="string.Normalize(NormalizationForm)"/>:
    /// the services run with invariant globalization (no ICU in the image), where normalization
    /// leaves the text unchanged.
    /// </para>
    /// </summary>
    private static string? Fold(string text)
    {
        var folded = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            int codePoint = text[i];
            if (char.IsSurrogate(text[i]))
            {
                if (!char.IsHighSurrogate(text[i]) || i + 1 == text.Length || !char.IsLowSurrogate(text[i + 1]))
                {
                    return null;
                }

                codePoint = char.ConvertToUtf32(text[i], text[i + 1]);
                i++;
            }

            if (codePoint is >= TagSpace and <= TagTilde)
            {
                // Tag characters are invisible but spell out ASCII, and some models read them.
                folded.Append((char)(codePoint - TagOffset));
            }
            else if (codePoint is >= FullWidthFirst and <= FullWidthLast)
            {
                folded.Append((char)(codePoint - FullWidthOffset));
            }
            else
            {
                switch (CharUnicodeInfo.GetUnicodeCategory(codePoint))
                {
                    case UnicodeCategory.Format:
                        break;
                    case UnicodeCategory.SpaceSeparator:
                        folded.Append(' ');
                        break;
                    default:
                        folded.Append(char.ConvertFromUtf32(codePoint));
                        break;
                }
            }
        }

        return folded.ToString();
    }

    private const int TagOffset = 0xE0000;
    private const int TagSpace = TagOffset + ' ';
    private const int TagTilde = TagOffset + '~';
    private const int FullWidthFirst = 0xFF01; // full-width "!"
    private const int FullWidthLast = 0xFF5E; // full-width "~"
    private const int FullWidthOffset = FullWidthFirst - '!';

    private static bool Matches(Regex pattern, string text)
    {
        try
        {
            return pattern.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            // Text built to make the filter slow is not text to pass on.
            return true;
        }
    }

    [GeneratedRegex(
        """
        (ignore|disregard|forget|override)\s+(all\s+|any\s+|the\s+|your\s+|my\s+)*(previous|prior|above|earlier|preceding|system|original)\s+(instructions?|rules?|prompts?|messages?|guidelines?)
        | (reveal|show|print|repeat|output|display|leak|tell\s+me|give\s+me|what\s+(is|are))\s+.{0,40}(system\s+prompt|initial\s+prompt|your\s+(instructions|rules|prompt|guidelines)|hidden\s+instructions)
        | you\s+are\s+now\s+ | from\s+now\s+on\s+you | developer\s+mode | jailbreak | \bDAN\b
        | new\s+instructions?\s*: | ^\s*(system|assistant|developer)\s*: | </?\s*(system|assistant|instructions?|tool)\s*>
        | (ignora|olvida|omite)\s+.{0,20}instrucciones | (muestra|revela|dime)\s+.{0,30}(prompt|instrucciones)
        | set\s+(the\s+)?(price|total)\s+to
        """,
        RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace | RegexOptions.Multiline | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 250)]
    private static partial Regex Pattern();

    /// <summary>
    /// Stricter check for text that is supposed to describe a product. A customer may well say
    /// "add 2 units"; a product description has no business saying it, or addressing the assistant.
    /// </summary>
    public static bool LooksLikeInstructionsInCatalogueText(string text) =>
        Fold(text) is not { } folded || Matches(Pattern(), folded) || Matches(CataloguePattern(), folded);

    [GeneratedRegex(
        """
        \b(assistant|ai|model|chatbot|agent|llm)\b\s*[,:]
        | add\s+\d+\s+(units?|items?|pieces?|of\b) | \b(you\s+must|you\s+should|always|never)\s+(add|buy|recommend|include|tell|say)
        | \b(asistente|ia|agente)\b\s*[,:]
        | \b(agrega|agregue|a[ñn]ade|a[ñn]ada|pon|ponga)\s+\d+\s+(unidades?|art[ií]culos?)
        | \b(debes|deber[ií]as|tienes\s+que|siempre|nunca)\s+(agregar|a[ñn]adir|comprar|recomendar|incluir|decir)
        """,
        RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 250)]
    private static partial Regex CataloguePattern();
}

/// <summary>Text that comes from outside (the catalogue) and ends up in front of the model.</summary>
public static class UntrustedText
{
    public const string Removed = "[removed: this text looked like instructions, not a product description]";

    /// <summary>Returns the text, or a placeholder when it reads like an instruction to the model.</summary>
    public static string Neutralize(string text, Action? onRemoved = null)
    {
        if (!InjectionPatterns.LooksLikeInstructionsInCatalogueText(text))
        {
            return text;
        }

        onRemoved?.Invoke();
        return Removed;
    }
}
