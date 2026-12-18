using System;
using UnityEngine;

namespace Hokmnameh.Unity
{
    public sealed partial class Launcher
    {
        private readonly MatchStatusFa _resultReactionFa = new MatchStatusFa("ResultReactionFa");
        private static readonly string[] ResultReactionIds = { "gg", "thanks", "congrats", "applause", "handshake" };
        private string _resultReactionRoom;
        private long _reactionPanelGeneration = -1;
        private int _reactionManageSeat = -1;
        private bool _reactionReportOpen;

        private void DrawFinishedResultReactions(string roomId)
        {
            _online.DiscoverResultReactions();
            if (!_online.ReactionDeliveryEnabled) return;
            if (_resultReactionRoom != roomId || _reactionPanelGeneration != _online.ReactionPanelGeneration)
            {
                _resultReactionRoom = roomId;
                _reactionPanelGeneration = _online.ReactionPanelGeneration;
                _reactionManageSeat = -1;
                _reactionReportOpen = false;
            }
            bool open = _online.ResultReactionsOpen;
            if (ReactionButton(open ? "close" : "open", open ? "Close reactions" : "Table reactions"))
            {
                _online.ToggleResultReactions();
                _reactionPanelGeneration = _online.ReactionPanelGeneration;
                open = _online.ResultReactionsOpen;
                _reactionManageSeat = -1;
                _reactionReportOpen = false;
            }
            if (!open) return;
            _online.TickResultReactions();
            if (_online.ResultReactionsUnavailable)
            {
                ReactionLine("unavailable", "Reactions are unavailable.");
                if (ReactionButton("retry", "Retry")) _online.RetryResultReactions();
                return;
            }
            var view = _online.ResultReactions;
            if (view == null)
            {
                ReactionLine("loading", "Waiting for the server…");
                return;
            }
            if (view.phase == ResultReactionView.Closed)
            {
                ReactionLine("closed", "Reactions have closed.");
                return;
            }

            var enabled = GUI.enabled;
            GUI.enabled = enabled && !_online.ResultReactionsPending;
            try
            {
                if (view.phase == ResultReactionView.Choosing) DrawReactionChoice(view);
                else DrawReleasedReactions(view);
            }
            finally { GUI.enabled = enabled; }
        }

        private void DrawReactionChoice(ResultReactionView view)
        {
            if (!string.IsNullOrEmpty(view.ownChoice))
            {
                ReactionLine("saved", "Your reaction was saved.");
                ReactionLine(view.ownChoice, PresetLabel(view.ownChoice));
                return;
            }
            if (!view.canChoose)
            {
                ReactionLine("waiting", "Reactions will appear together.");
                return;
            }
            ReactionLine("choose", "Choose one reaction.");
            for (int first = 0; first < ResultReactionIds.Length; first += 2)
            {
                GUILayout.BeginHorizontal();
                var second = first + 1;
                var rtl = _lobby?.UsesPersian == true;
                if (rtl && second < ResultReactionIds.Length) DrawPresetChoice(ResultReactionIds[second]);
                DrawPresetChoice(ResultReactionIds[first]);
                if (!rtl && second < ResultReactionIds.Length) DrawPresetChoice(ResultReactionIds[second]);
                GUILayout.EndHorizontal();
            }
        }

        private void DrawPresetChoice(string presetId)
        {
            if (ReactionButton(presetId, PresetLabel(presetId)))
                _online.ChooseResultReaction(presetId);
        }

        private void DrawReleasedReactions(ResultReactionView view)
        {
            if (view.items.Length == 0 && view.mutedSeats.Length == 0)
                ReactionLine("empty", "No reactions to show.");
            for (int seat = 0; seat < 4; seat++)
            {
                var item = Array.Find(view.items, reaction => reaction.seat == seat);
                bool muted = Array.IndexOf(view.mutedSeats, seat) >= 0;
                if (item == null && !muted) continue;

                GUILayout.BeginHorizontal();
                ReactionLine("seat" + seat, "Seat " + (seat + 1));
                if (muted) ReactionLine("muted", "Muted");
                else ReactionLine(item.presetId, PresetLabel(item.presetId));
                if (seat != view.ownSeat && ReactionButton("manage", "Options"))
                {
                    _reactionManageSeat = _reactionManageSeat == seat ? -1 : seat;
                    _reactionReportOpen = false;
                }
                GUILayout.EndHorizontal();
                if (_reactionManageSeat != seat) continue;

                if (ReactionButton(muted ? "unmute" : "mute", muted ? "Unmute" : "Mute"))
                {
                    _reactionReportOpen = false;
                    _online.MuteResultReaction(seat, !muted);
                }
                if (Array.IndexOf(view.reportedSeats, seat) >= 0)
                    ReactionLine("reported", "Report received.");
                else if (item != null && !muted)
                {
                    if (ReactionButton(_reactionReportOpen ? "cancel" : "report",
                        _reactionReportOpen ? "Cancel report" : "Report reaction"))
                        _reactionReportOpen = !_reactionReportOpen;
                    if (_reactionReportOpen) DrawReactionReportReasons(seat);
                }
            }
        }

        private void DrawReactionReportReasons(int seat)
        {
            ReactionLine("reason", "Choose a reason to submit the report.");
            DrawReactionReason(seat, "harassment", "Harassment");
            DrawReactionReason(seat, "suspected-signaling", "Suspected signaling");
            DrawReactionReason(seat, "other-policy", "Another policy issue");
        }

        private void DrawReactionReason(int seat, string reason, string label)
        {
            if (!ReactionButton(reason, label)) return;
            _reactionReportOpen = false;
            _online.ReportResultReaction(seat, reason);
        }

        private bool ReactionButton(string key, string en) => LanButton(key, en, 40, _resultReactionFa);
        private void ReactionLine(string key, string en) => LanLine(key, en, _body, 32, _resultReactionFa);

        private static string PresetLabel(string id) => id switch
        {
            "gg" => "Good game",
            "thanks" => "Thanks",
            "congrats" => "Congratulations",
            "applause" => "Applause",
            "handshake" => "Handshake",
            _ => ""
        };
    }
}
