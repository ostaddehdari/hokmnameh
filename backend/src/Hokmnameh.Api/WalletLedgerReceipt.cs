namespace Hokmnameh.Api;

internal enum WalletCurrency { Soft = 1, Hard = 2 }

// The authority assigns one stable, globally unique event identifier to each
// authorized posting (including its account and currency). Never use a fresh
// client nonce as the identifier on retry. A compensation has its own namespace
// and is keyed by the original event, not by a newly generated reversal ID.
internal readonly record struct WalletLedgerKey(Guid EvidenceId, bool IsCompensation = false);

internal readonly record struct WalletLedgerRow(WalletLedgerKey Key, Guid AccountId, WalletCurrency Currency,
    long Delta, string PolicyVersion, Guid? CorrectionEvidenceId, long BalanceBefore, long BalanceAfter);

internal readonly record struct WalletLockedBalance(Guid AccountId, WalletCurrency Currency, long Balance);

internal enum WalletLedgerWriteDecision { Append, AlreadyRecorded, Conflict }

internal readonly record struct WalletLedgerPlan(WalletLedgerWriteDecision Decision, WalletLedgerRow? Row = null);

// Pure storage preconditions for already-authorized economic events. This
// class does not decide eligibility, amounts, prices, entitlement, or payment
// validity; it is not an economy service and never mutates a wallet.
internal sealed class WalletLedgerReceipt
{
    public WalletLedgerKey Key { get; }
    internal Guid AccountId => _accountId;
    internal WalletCurrency Currency => _currency;
    private readonly Guid _accountId;
    private readonly WalletCurrency _currency;
    private readonly long _delta;
    private readonly string _policyVersion;
    private readonly Guid? _correctionEvidenceId;
    private readonly WalletLedgerRow? _original;

    private WalletLedgerReceipt(WalletLedgerKey key, Guid accountId, WalletCurrency currency, long delta,
        string policyVersion, Guid? correctionEvidenceId = null, WalletLedgerRow? original = null)
    {
        if (key.EvidenceId == Guid.Empty || accountId == Guid.Empty || !KnownCurrency(currency) ||
            delta == 0 || delta == long.MinValue)
            throw new ArgumentException("Canonical evidence, account, currency and a nonzero amount are required.");
        ArgumentException.ThrowIfNullOrWhiteSpace(policyVersion);
        Key = key;
        _accountId = accountId;
        _currency = currency;
        _delta = delta;
        _policyVersion = policyVersion;
        _correctionEvidenceId = correctionEvidenceId;
        _original = original;
    }

    public static WalletLedgerReceipt FromAuthorizedGrant(Guid evidenceId, Guid accountId,
        WalletCurrency currency, long amount, string policyVersion)
    {
        if (amount <= 0) throw new ArgumentOutOfRangeException(nameof(amount));
        return new WalletLedgerReceipt(new WalletLedgerKey(evidenceId), accountId, currency, amount, policyVersion);
    }

    public static WalletLedgerReceipt FromAuthorizedDebit(Guid evidenceId, Guid accountId,
        WalletCurrency currency, long amount, string policyVersion)
    {
        if (amount <= 0) throw new ArgumentOutOfRangeException(nameof(amount));
        return new WalletLedgerReceipt(new WalletLedgerKey(evidenceId), accountId, currency, -amount, policyVersion);
    }

    // Only the exact inverse of one original posting is representable. Reversing
    // a reversal, changing currency/account, partial refunds and negative
    // balances are deliberately not supported by this storage contract.
    // correctionEvidenceId identifies a trusted authorization, not a client.
    public static WalletLedgerReceipt FromAuthorizedCompensation(WalletLedgerRow original,
        Guid correctionEvidenceId, string policyVersion)
    {
        if (!ValidRow(original) || original.Key.IsCompensation ||
            correctionEvidenceId == Guid.Empty || correctionEvidenceId == original.Key.EvidenceId)
            throw new ArgumentException("An original canonical posting and distinct correction evidence are required.");
        return new WalletLedgerReceipt(new WalletLedgerKey(original.Key.EvidenceId, true),
            original.AccountId, original.Currency, -original.Delta, policyVersion, correctionEvidenceId, original);
    }

    // Future transaction adapter contract:
    // 1. Serialize operations for the canonical evidence (original and reversal)
    //    and lock the target account/currency balance.
    // 2. Read ALL committed rows for Key, even under other accounts/currencies.
    //    For compensation, read ALL committed rows for the original key as well.
    // 3. Hold locks through the entire transaction, enforce one immutable row
    //    per key at storage level, and append the row + update its balance atomically.
    // Here there is no persistence, no balance initialization, and no mutation.
    public WalletLedgerPlan CompareLockedState(IReadOnlyCollection<WalletLedgerRow> committedForKey,
        WalletLockedBalance? lockedBalance, IReadOnlyCollection<WalletLedgerRow>? committedOriginal = null)
    {
        ArgumentNullException.ThrowIfNull(committedForKey);
        if (_original is WalletLedgerRow original)
        {
            if (committedOriginal == null || committedOriginal.Count != 1 ||
                committedOriginal.Single() != original)
                return Conflict();
        }
        else if (committedOriginal != null && committedOriginal.Count != 0) return Conflict();

        if (committedForKey.Count != 0)
        {
            if (committedForKey.Count != 1) return Conflict();
            var row = committedForKey.Single();
            // Exact history is a no-op, even after a later balance change.
            // Conflicting evidence reuse and corrupt history fail closed.
            return ValidRow(row) && row.Key == Key && row.AccountId == _accountId &&
                row.Currency == _currency && row.Delta == _delta &&
                row.PolicyVersion == _policyVersion && row.CorrectionEvidenceId == _correctionEvidenceId
                ? new WalletLedgerPlan(WalletLedgerWriteDecision.AlreadyRecorded) : Conflict();
        }

        if (lockedBalance is not WalletLockedBalance wallet ||
            wallet.AccountId != _accountId || wallet.Currency != _currency ||
            !TryBalance(wallet.Balance, _delta, out long after))
            return Conflict();

        var append = new WalletLedgerRow(Key, _accountId, _currency, _delta, _policyVersion,
            _correctionEvidenceId, wallet.Balance, after);
        return new WalletLedgerPlan(WalletLedgerWriteDecision.Append, append);
    }

    private static WalletLedgerPlan Conflict() => new WalletLedgerPlan(WalletLedgerWriteDecision.Conflict);

    private static bool KnownCurrency(WalletCurrency currency) => currency is WalletCurrency.Soft or WalletCurrency.Hard;

    private static bool ValidRow(WalletLedgerRow row) =>
        row.Key.EvidenceId != Guid.Empty && row.AccountId != Guid.Empty && KnownCurrency(row.Currency) &&
        row.Delta != 0 && row.Delta != long.MinValue && !string.IsNullOrWhiteSpace(row.PolicyVersion) &&
        (row.Key.IsCompensation
            ? row.CorrectionEvidenceId is Guid id && id != Guid.Empty && id != row.Key.EvidenceId
            : row.CorrectionEvidenceId == null) &&
        TryBalance(row.BalanceBefore, row.Delta, out long after) && after == row.BalanceAfter;

    private static bool TryBalance(long before, long delta, out long after)
    {
        after = 0;
        if (before < 0) return false;
        try { after = checked(before + delta); }
        catch (OverflowException) { return false; }
        return after >= 0;
    }
}
