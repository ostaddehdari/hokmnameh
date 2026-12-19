using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Hokmnameh.Api;

internal enum SocialChatDisposition : short { Accepted = 0, Abuse = 1, Harassment = 2, Flood = 3 }
internal enum SocialChatRuleKind { Abuse, Harassment }
internal sealed record SocialChatRule(string Id, string Phrase, SocialChatRuleKind Kind);
internal sealed record SocialChatDecision(SocialChatDisposition Disposition, string? RuleId = null);
internal enum SocialChatCaseReason : short { Abuse = 0, Harassment = 1, IncorrectFilter = 2 }
internal enum SocialChatCaseState : short { Open = 0, Confirmed = 1, Dismissed = 2, AppealPending = 3, Upheld = 4, Overturned = 5, FilterUpheld = 6 }
internal enum SocialChatStaffPermission { ReadEvidence, Decide, ResolveAppeal, Retention, LegalErasure }
internal enum SocialChatSendStatus { Accepted, Rejected, Unavailable, Conflict }
internal sealed record SocialChatSendReceipt(SocialChatSendStatus Status, Guid? MessageId = null);
internal sealed record SocialChatReview(Guid CaseId, Guid SubjectAccount, SocialChatCaseReason Reason,
    SocialChatCaseState State, long Revision, DateTimeOffset CreatedAt, string PolicyVersion,
    SocialChatDisposition OriginalDisposition, string? RuleId, string Evidence);
internal sealed record SocialChatOwnCase(Guid CaseId, SocialChatCaseState State, long Revision,
    short? SanctionTier, DateTimeOffset? ChatRestrictedUntil, DateTimeOffset? AppealUntil);

// Only the trusted server-side policy provider may construct the approved version used
// for a send/decision. No built-in lexicon, thresholds or default authorizations.
internal sealed class SocialChatPolicy
{
    internal string Version { get; }
    internal int MaxCharacters { get; }
    internal TimeSpan Window { get; }
    internal int MaxAttempts { get; }
    internal int MaxRepeated { get; }
    internal TimeSpan MessageRetention { get; }
    internal TimeSpan CaseRetention { get; }
    internal TimeSpan AppealWindow { get; }
    internal TimeSpan EscalationWindow { get; }
    internal TimeSpan TierTwoRestriction { get; }
    internal TimeSpan TierThreeRestriction { get; }
    internal IReadOnlyList<(string Id, string Folded, SocialChatRuleKind Kind)> Rules { get; }

    internal SocialChatPolicy(string version, bool approved, int maxCharacters,
        TimeSpan window, int maxAttempts, int maxRepeated, TimeSpan messageRetention,
        TimeSpan caseRetention, TimeSpan appealWindow, TimeSpan escalationWindow,
        TimeSpan tierTwoRestriction, TimeSpan tierThreeRestriction, IEnumerable<SocialChatRule> rules)
    {
        if (!approved || !Identifier(version) || maxCharacters is < 1 or > 1024 ||
            window <= TimeSpan.Zero || window > TimeSpan.FromHours(1) ||
            maxAttempts is < 1 or > 100 || maxRepeated is < 1 || maxRepeated > maxAttempts ||
            messageRetention < window || messageRetention > TimeSpan.FromDays(365) ||
            appealWindow <= TimeSpan.Zero || caseRetention < appealWindow || caseRetention > TimeSpan.FromDays(365) ||
            escalationWindow <= TimeSpan.Zero || escalationWindow > caseRetention ||
            tierTwoRestriction <= TimeSpan.Zero || tierThreeRestriction < tierTwoRestriction ||
            tierThreeRestriction > caseRetention)
            throw new ArgumentException("Invalid or unapproved chat policy.");
        ArgumentNullException.ThrowIfNull(rules);
        var compiled = rules.Take(2049).Select(rule =>
        {
            if (!Identifier(rule.Id) || !Enum.IsDefined(rule.Kind) || rule.Phrase is null ||
                rule.Phrase.Length > 128 || !PersianChatModeration.TryFold(rule.Phrase, 128, out var tokens))
                throw new ArgumentException("Invalid chat moderation rule.");
            var folded = PersianChatModeration.JoinFolded(tokens);
            if (folded.Length is < 2 or > 64) throw new ArgumentException("Invalid chat rule length.");
            return (rule.Id, folded, rule.Kind);
        }).ToArray();
        if (compiled.Length is < 1 or > 2048 || compiled.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() != compiled.Length ||
            compiled.Select(x => x.folded).Distinct(StringComparer.Ordinal).Count() != compiled.Length)
            throw new ArgumentException("Chat moderation rules must have unique IDs and patterns.");
        Version = version; MaxCharacters = maxCharacters; Window = window; MaxAttempts = maxAttempts;
        MaxRepeated = maxRepeated; MessageRetention = messageRetention; CaseRetention = caseRetention;
        AppealWindow = appealWindow; EscalationWindow = escalationWindow;
        TierTwoRestriction = tierTwoRestriction; TierThreeRestriction = tierThreeRestriction;
        Rules = Array.AsReadOnly(compiled.OrderBy(x => x.Id, StringComparer.Ordinal).ToArray());
    }

    internal static bool Identifier(string? value) => value is { Length: >= 1 and <= 64 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    // Only independently confirmed incidents count. The first is a warning;
    // subsequent confirmed incidents increase the restriction tier without
    // touching account status, MMR, currencies or existing game sessions.
    internal (short Tier, DateTimeOffset? Until) Escalate(long priorConfirmed, DateTimeOffset now) =>
        priorConfirmed switch
        {
            0 => (1, null),
            1 => (2, now + TierTwoRestriction),
            _ => (3, now + TierThreeRestriction)
        };
}

internal static class PersianChatModeration
{
    // Normalize compatibility forms, Arabic/Persian equivalents, diacritics,
    // tatweel, bidi/zero-width marks and common mixed-alphabet substitutions.
    // Separators produce bounded word tokens; rule matching can join them but
    // never searches arbitrary substrings of other words.
    internal static bool TryFold(string? message, int maxCharacters, out string[] tokens)
    {
        tokens = [];
        if (message is null || message.Length == 0 || message.Length > maxCharacters ||
            string.IsNullOrWhiteSpace(message)) return false;
        string normalized;
        try { normalized = message.Normalize(NormalizationForm.FormKC); }
        catch (ArgumentException) { return false; }
        var words = new List<string>();
        var word = new StringBuilder();
        void Flush() { if (word.Length > 0) { words.Add(word.ToString()); word.Clear(); } }
        Rune? previous = null;
        bool visibleContent = false;
        foreach (var original in normalized.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(original);
            if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or
                UnicodeCategory.EnclosingMark or UnicodeCategory.Format || original.Value == 0x0640)
                continue;
            if (category is UnicodeCategory.Control or UnicodeCategory.PrivateUse or UnicodeCategory.Surrogate)
            {
                if (Rune.IsWhiteSpace(original)) { Flush(); previous = null; continue; }
                return false;
            }
            visibleContent |= !Rune.IsWhiteSpace(original);
            var rune = FoldRune(original);
            if (!Rune.IsLetterOrDigit(rune)) { Flush(); previous = null; continue; }
            // Collapsing repeated letters on both rules and input catches stretched obfuscation.
            if (previous != rune) word.Append(rune.ToString());
            previous = rune;
        }
        Flush();
        // Emoji-only content is valid but cannot evade the repeated-send/flood detector:
        // its fingerprint falls back to the exact message rather than an empty key.
        tokens = words.ToArray();
        return visibleContent;
    }

    private static Rune FoldRune(Rune original)
    {
        var value = Rune.ToLowerInvariant(original).Value;
        value = value switch
        {
            0x064A or 0x0649 or 0x0626 => 0x06CC, // ي ى ئ -> ی
            0x0643 => 0x06A9,                  // ك -> ک
            0x0622 or 0x0623 or 0x0625 or 0x0671 => 0x0627,
            0x0629 or 0x06C1 or 0x06C0 => 0x0647,
            0x0624 => 0x0648,
            >= 0x0660 and <= 0x0669 => value - 0x0660 + '0',
            >= 0x06F0 and <= 0x06F9 => value - 0x06F0 + '0',
            _ => value
        };
        value = value switch { '0' => 'o', '1' => 'i', '3' => 'e', '4' => 'a', '5' => 's', '7' => 't',
            '@' => 'a', '$' => 's', _ => value };
        return new Rune(value);
    }

    // Keep token boundaries for matching whole words, but collapse repetitions
    // across separators too: spacing each repeated letter must not bypass an
    // otherwise recognized rule or repeated-send fingerprint.
    internal static string JoinFolded(IEnumerable<string> tokens)
    {
        var joined = new StringBuilder();
        Rune? previous = null;
        foreach (var token in tokens) AppendFolded(joined, token, ref previous);
        return joined.ToString();
    }

    private static void AppendFolded(StringBuilder joined, string token, ref Rune? previous)
    {
        foreach (var rune in token.EnumerateRunes())
        {
            if (previous != rune) joined.Append(rune.ToString());
            previous = rune;
        }
    }

    internal static SocialChatDecision Classify(SocialChatPolicy policy, IReadOnlyList<string> tokens,
        long recentAttempts, long repeatedAttempts)
    {
        if (recentAttempts >= policy.MaxAttempts) return new(SocialChatDisposition.Flood);
        if (repeatedAttempts >= policy.MaxRepeated) return new(SocialChatDisposition.Harassment);
        var rules = policy.Rules.ToDictionary(x => x.Folded, StringComparer.Ordinal);
        for (int start = 0; start < tokens.Count; start++)
        {
            var candidate = new StringBuilder();
            Rune? previous = null;
            for (int i = start; i < tokens.Count; i++)
            {
                AppendFolded(candidate, tokens[i], ref previous);
                if (candidate.Length > 64) break;
                if (rules.TryGetValue(candidate.ToString(), out var rule))
                    return new(rule.Kind == SocialChatRuleKind.Abuse ? SocialChatDisposition.Abuse : SocialChatDisposition.Harassment,
                        rule.Id);
            }
        }
        return new(SocialChatDisposition.Accepted);
    }
}

// Protected evidence encryption: a server key must be obtained outside source
// control. The keyring resolves a historical key for reads; unavailable keys
// return no evidence, never plaintext. Key IDs are identifiers only.
internal sealed class SocialChatEvidenceKey
{
    internal string Id { get; }
    private readonly byte[] _encryption;
    private readonly byte[] _fingerprint;
    internal SocialChatEvidenceKey(string id, byte[] encryption, byte[] fingerprint)
    {
        if (!SocialChatPolicy.Identifier(id) || encryption.Length != 32 || fingerprint.Length != 32 ||
            CryptographicOperations.FixedTimeEquals(encryption, fingerprint))
            throw new ArgumentException("Separate 256-bit chat evidence and fingerprint keys are required.");
        Id = id; _encryption = (byte[])encryption.Clone(); _fingerprint = (byte[])fingerprint.Clone();
    }

    internal byte[] Fingerprint(string scope, string text) => HMACSHA256.HashData(_fingerprint,
        Encoding.UTF8.GetBytes(scope + "\0" + text));

    internal byte[] Encrypt(Guid messageId, Guid sender, Guid recipient, string text)
    {
        byte[] plain = Encoding.UTF8.GetBytes(text);
        byte[] envelope = new byte[28 + plain.Length]; // 12 byte nonce, 16 byte tag, ciphertext
        RandomNumberGenerator.Fill(envelope.AsSpan(0, 12));
        try
        {
            using var aes = new AesGcm(_encryption, 16);
            aes.Encrypt(envelope.AsSpan(0, 12), plain, envelope.AsSpan(28), envelope.AsSpan(12, 16),
                Aad(messageId, sender, recipient));
            return envelope;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal string? Decrypt(Guid messageId, Guid sender, Guid recipient, byte[] envelope)
    {
        if (envelope.Length is < 29 or > 4124) return null;
        byte[] plain = new byte[envelope.Length - 28];
        try
        {
            using var aes = new AesGcm(_encryption, 16);
            aes.Decrypt(envelope.AsSpan(0, 12), envelope.AsSpan(28), envelope.AsSpan(12, 16), plain,
                Aad(messageId, sender, recipient));
            return new UTF8Encoding(false, true).GetString(plain);
        }
        catch (CryptographicException) { return null; }
        catch (DecoderFallbackException) { return null; }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static byte[] Aad(Guid messageId, Guid sender, Guid recipient) =>
        Encoding.ASCII.GetBytes($"social-chat-v1:{messageId:N}:{sender:N}:{recipient:N}");
}

// Only aggregate confusion-matrix counts leave an authorized labeled offline
// evaluation; raw corpus, identities and examples remain outside telemetry.
// Repeated-send context is supplied by the evaluator, not guessed from labels.
internal sealed record SocialChatLabeledExample(string Message, bool ShouldBlock, long Attempts, long Repeated);
internal sealed record SocialChatQuality(long TruePositive, long FalsePositive, long TrueNegative, long FalseNegative, long Invalid)
{
    internal double? FalsePositiveRate => FalsePositive + TrueNegative == 0 ? null : (double)FalsePositive / (FalsePositive + TrueNegative);
    internal double? FalseNegativeRate => FalseNegative + TruePositive == 0 ? null : (double)FalseNegative / (FalseNegative + TruePositive);
}
internal static class SocialChatQualityAssessment
{
    internal static SocialChatQuality Evaluate(SocialChatPolicy policy, IEnumerable<SocialChatLabeledExample> examples)
    {
        long tp = 0, fp = 0, tn = 0, fn = 0, invalid = 0;
        foreach (var example in examples.Take(100_000))
        {
            if (example.Attempts < 0 || example.Repeated < 0 || example.Repeated > example.Attempts ||
                !PersianChatModeration.TryFold(example.Message, policy.MaxCharacters, out var tokens)) { invalid++; continue; }
            bool blocked = PersianChatModeration.Classify(policy, tokens, example.Attempts, example.Repeated).Disposition != SocialChatDisposition.Accepted;
            if (blocked && example.ShouldBlock) tp++;
            else if (blocked) fp++;
            else if (example.ShouldBlock) fn++;
            else tn++;
        }
        return new(tp, fp, tn, fn, invalid);
    }
}
