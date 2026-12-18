namespace Hokmnameh.Unity
{
    public static class LobbyPresentationPolicy
    {
        public const string UnknownValue = "—";
        public static string[] MetricLabels() => new[] { "Cup", "League", "Coins", "Diamonds", "Missions" };

        // Preserve external selection only when no modal owns keyboard focus.
        // When a modal is open, neither a background button nor any external
        // event-system control can retain selection.
        public static bool KeepSelection(bool modalOpen, bool insideLobby, bool insideActiveModal, bool interactable)
            => modalOpen ? insideActiveModal && interactable : !insideLobby || interactable;

        // A native callback can race modal recreation or the OS safe-area state.
        public static bool CanInvokeAccessibility(bool currentHierarchy, bool activeModal, bool activeControl,
            bool interactable, bool assistiveActive) =>
            currentHierarchy && activeModal && activeControl && interactable && assistiveActive;

        public static bool CanInvokeModalAction(bool currentHierarchy, bool activeModal, bool activeControl) =>
            currentHierarchy && activeModal && activeControl;
    }
}
