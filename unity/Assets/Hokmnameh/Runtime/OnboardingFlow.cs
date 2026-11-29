using System;
using System.Collections.Generic;

namespace Hokmnameh.Unity
{
    // Network-independent guard for guest request fan-in and repeated practice taps.
    public sealed class OnboardingFlow
    {
        private readonly List<Action> _guestReady = new List<Action>();
        private bool _guestPending;
        private bool _practicePending;

        public bool RequestGuest(Action onReady)
        {
            if (onReady != null) _guestReady.Add(onReady);
            if (_guestPending) return false;
            _guestPending = true;
            return true;
        }

        public void CompleteGuest(bool success)
        {
            _guestPending = false;
            var callbacks = _guestReady.ToArray();
            _guestReady.Clear();
            if (!success) return;
            Exception failure = null!;
            foreach (var callback in callbacks)
            {
                try { callback(); }
                catch (Exception error) { if (failure == null) failure = error; }
            }
            if (failure != null) throw new InvalidOperationException("Guest ready callback failed", failure);
        }

        public bool BeginPractice()
        {
            if (_practicePending) return false;
            _practicePending = true;
            return true;
        }
        public void EndPractice() => _practicePending = false;
    }
}
