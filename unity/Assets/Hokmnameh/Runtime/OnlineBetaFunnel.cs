using System;
using Hokmnameh.Core;
#if UNITY_EDITOR || UNITY_INCLUDE_INSTRUMENTATION
using System.Collections.Generic;
using UnityEngine;
#endif

namespace Hokmnameh.Unity
{
    public sealed partial class OnlineClient
    {
#if UNITY_EDITOR || UNITY_INCLUDE_INSTRUMENTATION
        private const string FunnelPrefix = "/api/v1/beta-funnel/";
        private const string FunnelPolicy = "development-funnel-v1";
        private string _funnelBearer;
        private bool _funnelLoaded, _funnelPending, _funnelAllowed, _funnelUnavailable;
        private DateTime _funnelSentDay;
        private readonly HashSet<string> _funnelSent = new HashSet<string>(StringComparer.Ordinal);

        [Serializable]
        private sealed class FunnelConsentView
        {
            public string policyRevision = "";
            public bool allowed = false;
        }

        private bool CanUseFunnel() => (Application.isEditor || Debug.isDebugBuild) && !_stopped && !string.IsNullOrEmpty(_token) &&
            DevPhoneEndpointGuard.IsLocalDevelopmentUrl(_baseUrl);

        internal void DrawBetaFunnelConsent()
        {
            if (!CanUseFunnel()) return;
            if (_funnelBearer != _token)
            {
                _funnelBearer = _token;
                _funnelLoaded = _funnelPending = _funnelAllowed = _funnelUnavailable = false;
                _funnelSent.Clear();
            }
            GUILayout.Label("Optional local development diagnostics");
            GUILayout.Label("Sends daily training, join and hand-completion steps to the local development API. Withdraw to erase saved steps.");
            if (!_funnelLoaded)
            {
                if (!_funnelPending && GUILayout.Button(_funnelUnavailable ? "Retry consent status" : "Check consent status"))
                    ReadFunnelConsent();
                return;
            }
            GUILayout.Label(_funnelAllowed ? "Diagnostics: allowed" : "Diagnostics: off");
            if (!_funnelPending && GUILayout.Button(_funnelAllowed ? "Withdraw and erase" : "Allow local diagnostics"))
                SetFunnelConsent(!_funnelAllowed);
            if (_funnelUnavailable) GUILayout.Label("The local API did not confirm the change.");
        }

        private void ReadFunnelConsent()
        {
            string bearer = _token;
            _funnelPending = true;
            _runner.StartCoroutine(Request("GET", FunnelPrefix + "consent", null, data =>
            {
                var view = JsonUtility.FromJson<FunnelConsentView>(data);
                if (view == null || view.policyRevision != FunnelPolicy) throw new FormatException();
                _funnelLoaded = true; _funnelAllowed = view.allowed; _funnelPending = _funnelUnavailable = false;
                ReportBetaStep("session-start");
            }, onFailure: () => { _funnelPending = false; _funnelUnavailable = true; },
                quiet: true, isCurrent: () => CanUseFunnel() && _token == bearer));
        }

        private void SetFunnelConsent(bool allowed)
        {
            string bearer = _token;
            _funnelPending = true;
            if (!allowed) _funnelAllowed = false;
            string body = "{\"policyRevision\":\"" + FunnelPolicy + "\",\"allowed\":" + (allowed ? "true" : "false") + "}";
            _runner.StartCoroutine(Request("PUT", FunnelPrefix + "consent", body, _ =>
            {
                _funnelAllowed = allowed; _funnelPending = _funnelUnavailable = false;
                _funnelSent.Clear();
                if (allowed) ReportBetaStep("session-start");
            }, onFailure: () => { _funnelPending = false; _funnelUnavailable = true; _funnelLoaded = false; },
                quiet: true, isCurrent: () => CanUseFunnel() && _token == bearer));
        }
#endif
        private void ReportBetaStep(string step)
        {
#if UNITY_EDITOR || UNITY_INCLUDE_INSTRUMENTATION
            if (!CanUseFunnel() || _funnelBearer != _token || !_funnelLoaded || !_funnelAllowed) return;
            var day = DateTime.UtcNow.Date;
            if (_funnelSentDay != day) { _funnelSentDay = day; _funnelSent.Clear(); }
            if (!_funnelSent.Add(step)) return;
            string bearer = _token;
            _runner.StartCoroutine(Request("POST", FunnelPrefix + "step", "{\"step\":\"" + step + "\"}", _ => { },
                quiet: true, isCurrent: () => CanUseFunnel() && _funnelAllowed && _token == bearer));
#endif
        }
    }
}
