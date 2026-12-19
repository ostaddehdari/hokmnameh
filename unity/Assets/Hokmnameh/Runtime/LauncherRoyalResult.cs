using System;
using UnityEngine;
using Hokmnameh.Core;

namespace Hokmnameh.Unity
{
    public sealed partial class Launcher
    {
        private OnlineClient _royalResultClient;
        private Guid _royalResultMatch;
        private long _royalResultIdentity;
        private RoyalResultSample _royalResultReceipt;
        private double _royalResultNext;
        
        private void DrawRoyalPieceReceipt(string roomId)
        {
            if(!Guid.TryParse(roomId,out var match)||match==Guid.Empty)return;
            if(_royalResultClient!=_online||_royalResultMatch!=match||_royalResultIdentity!=_online.RoyalResultIdentity)
            {
                _royalResultClient=_online;_royalResultMatch=match;_royalResultIdentity=_online.RoyalResultIdentity;_royalResultReceipt=null;
                _royalResultNext=0;
            }
            var reader=_online;double now=Time.realtimeSinceStartupAsDouble;
            bool Current()=>_mode==Mode.Online&&_online==reader&&_royalResultClient==reader&&_royalResultMatch==match&&reader.RoyalResultIdentity==_royalResultIdentity&&
                reader?.State?.room?.id==roomId&&reader.State.room.phase==(int)GamePhase.Finished&&reader.State.room.mode=="ranked";
            if(now>=_royalResultNext)
            {
                _royalResultNext=now+15;
                _royalResultReceipt=null;
                reader.ReadRoyalResult(match,sample=>{if(Current())_royalResultReceipt=sample;},Current);
            }
            // Read-only inline result; no wait, modal, reward inference or
            // navigation gate. A missing/corrected receipt cannot promise a piece.
            if(_royalResultReceipt?.status=="Awarded")
                GUILayout.Label("Royal piece · "+_royalResultReceipt.pieceId,_body);
            else if(_royalResultReceipt?.status=="Compensated")
                GUILayout.Label("Royal piece · corrected",_body);
        }
    }
}
