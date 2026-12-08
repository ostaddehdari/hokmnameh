#nullable enable
using Hokmnameh.Core;

namespace Hokmnameh.Unity
{
    // Presentation-only checks on public cards already seen. No hand, deck,
    // seed, prediction, or live-play command is accepted by these helpers.
    internal static class PracticeReviewRules
    {
        internal const int MaxTricks = 13;

        internal static bool IsConsistent(CardPlayed[]? cards, int winner, int trump)
        {
            if (cards == null || cards.Length != 4 || cards[0] == null ||
                winner is < 0 or > 3 || trump is < 0 or > 3) return false;
            int first = cards[0].seat;
            if (first is < 0 or > 3) return false;
            ulong seen = 0;
            for (int i = 0; i < cards.Length; i++)
            {
                var played = cards[i];
                if (played == null || played.seat != (first + i) % 4 ||
                    played.card is < 0 or > 51 || (seen & (1UL << played.card)) != 0)
                    return false;
                seen |= 1UL << played.card;
            }
            // Validate the reported winner; never replace it with a guess.
            return HokmGame.DetermineTrickWinner(cards, trump) == winner;
        }

        internal static int CapturedCount(int capturedMask, int reportedCount)
        {
            if (reportedCount is < 0 or > MaxTricks) return 0;
            int count = 0;
            for (int number = 1; number <= reportedCount; number++)
                if ((capturedMask & (1 << (number - 1))) != 0) count++;
            return count;
        }

        // Trick numbers are one-based. Zero means no captured trick in that direction.
        internal static int FindCaptured(int capturedMask, int reportedCount, int from, int direction)
        {
            if (reportedCount is < 1 or > MaxTricks || from < 1 || from > reportedCount ||
                (direction != -1 && direction != 1)) return 0;
            for (int number = from + direction; number >= 1 && number <= reportedCount; number += direction)
                if ((capturedMask & (1 << (number - 1))) != 0) return number;
            return 0;
        }
    }
}
