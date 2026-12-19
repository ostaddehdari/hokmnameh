using Hokmnameh.Core;

namespace Hokmnameh.Unity
{
    internal static class ClientReleaseProtocol
    {
        internal const string Header = "X-Hokm-Client-Protocol";
        internal const string Version = "1";
        internal const string RulesHeader = "X-Hokm-Ruleset";
        internal const string Rules = ClassicRules.ImmutableId;
    }
}
