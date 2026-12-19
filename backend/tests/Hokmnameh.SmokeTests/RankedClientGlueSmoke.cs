#nullable disable
#pragma warning disable 0649
using System;
using System.Collections;
using System.Collections.Generic;
using System.Text.Json;
using Hokmnameh.Unity;

// Only a headless compile/request transport shim for the two narrow Unity
// runtime partials, never a substitute for the actual Unity Editor or device.
namespace UnityEngine
{
    internal static class Time { internal static double realtimeSinceStartupAsDouble; }
    internal static class GUI { internal static bool enabled=true; }
    internal static class GUIUtility { internal static string systemCopyBuffer; }
    internal enum EventType { Layout }
    internal sealed class Event { internal static Event current=new();internal EventType type=EventType.Layout; }
    internal static class GUILayout
    {
        internal static object Height(int h)=>null;
        internal static bool Button(string text,params object[] options)=>false;
        internal static void Label(string text,object style){}
        internal static void BeginVertical(string style){}
        internal static void EndVertical(){}
        internal static void BeginHorizontal(){}
        internal static void EndHorizontal(){}
        internal static string TextField(string text,int max,params object[] options)=>text;
    }
}
namespace Hokmnameh.Unity
{
    internal sealed class RankedGlueRunner
    {
        internal void StartCoroutine(IEnumerator e){while(e.MoveNext()){};}
    }
    internal sealed record RankedGlueProfile(string accountId);
    internal sealed record RankedGlueRequest(string Method,string Path,string Body,Action<string> Success,Action Error,Func<bool> Current,
        Action Unauthorized,Action<long> HttpFailure)
    {
        internal void Reply(string json){if(Current?.Invoke()!=false)Success?.Invoke(json);}
    }
    public sealed partial class OnlineClient
    {
        private readonly RankedGlueRunner _runner=new();
        private readonly string _baseUrl;
        private string _accountId,_token;private bool _stopped;
        internal RankedGlueProfile Profile {get;private set;}
        internal bool HasRoom {get;private set;}
        internal readonly List<RankedGlueRequest> Sent=new();
        internal OnlineClient(string baseUrl,Guid actor)
        {_baseUrl=baseUrl;_accountId=actor.ToString("D");_token="disposable-local-fixture";Profile=new(_accountId);}
        private IEnumerator Request(string method,string path,string json,Action<string> onSuccess,string ifMatch=null,
            Action onFailure=null,bool quiet=false,Func<bool> isCurrent=null,Action onUnauthorized=null,Action<long> onHttpFailure=null)
        {if(isCurrent?.Invoke()!=false)Sent.Add(new(method,path,json,onSuccess,onFailure,isCurrent,onUnauthorized,onHttpFailure));yield break;}
        internal void SwitchForFixture(Guid actor)
        {CloseRankedPlayerStatus();_accountId=actor.ToString("D");_token="replacement-local-fixture";Profile=new(_accountId);}
    }
    public sealed partial class Launcher {private OnlineClient _online;private object _body;}
}
internal static class RankedClientGlueSmoke
{
    internal static void Run(Action<bool,string> assert)
    {
        var actor=Guid.NewGuid();var now=DateTimeOffset.UnixEpoch.AddDays(20000);
        var local=new OnlineClient("http://127.0.0.1:5081/hokmnameh",actor);
        RankedStatusSample Idle()=>new(){accountId=actor.ToString("D"),serverTime=now.ToString("O"),queue=new(){state="idle"},
            recentSeasons=Array.Empty<RankedSeasonSample>(),invitations=Array.Empty<RankedInviteSample>(),duoEnabled=true};
        void At(double time)=>UnityEngine.Time.realtimeSinceStartupAsDouble=time;
        string Json(RankedStatusSample s)=>UnityEngine.JsonUtility.ToJson(s);
        At(10);local.ToggleRankedPlayerStatus();
        assert(local.Sent.Count==1&&local.Sent[^1].Path.EndsWith("/status"),"ranked panel reads own status instead of writing automatically");
        At(10.1);local.Sent[^1].Reply(Json(Idle()));local.RankedJoinSolo();
        assert(local.Sent.Count==2&&local.Sent[^1].Method=="POST"&&local.Sent[^1].Path.EndsWith("/solo"),"exact explicit Solo command");
        using var request=JsonDocument.Parse(local.Sent[^1].Body);
        var ticket=request.RootElement.GetProperty("ticketId").GetString();
        assert(request.RootElement.EnumerateObject().Count()==1&&Guid.TryParse(ticket,out _),"Solo body is only opaque ticket, never profile or MMR");
        local.RankedJoinSolo();assert(local.Sent.Count==2,"duplicate click fenced while pending");
        local.Sent[^1].Reply("{}");assert(local.Sent[^1].Path.EndsWith("/status"),"write follows authoritative refresh");
        var queued=Idle();queued.queue=new(){state="queued",ticketId=ticket,partySize=1,canCancel=true,enqueuedAt=now.ToString("O"),networkObservedAt=now.ToString("O"),networkRttMs=35};
        At(10.2);local.Sent[^1].Reply(Json(queued));assert(local.RankedQueue.CanCancel,"current queue enables exact cancellation");
        At(19);local.RankedCancel();assert(local.Sent.Count==3,"stale cancel cannot write");
        local.RefreshRankedPlayerStatus();
        var reserved=Idle();reserved.queue=new(){state="reserved",ticketId=ticket,reservationId=Guid.NewGuid().ToString("D"),partySize=1,
            enqueuedAt=now.ToString("O"),networkObservedAt=now.ToString("O"),networkRttMs=35,
            ready=new(){status="Pending",revision=2,readyCount=2,deadline=now.AddSeconds(20).ToString("O"),canAnswer=true}};
        At(19.1);local.Sent[^1].Reply(Json(reserved));local.RankedAnswerReady(true);
        using var ready=JsonDocument.Parse(local.Sent[^1].Body);
        assert(local.Sent[^1].Path.EndsWith("/ready/"+reserved.queue.reservationId)&&ready.RootElement.GetProperty("expectedRevision").GetInt32()==2&&
            ready.RootElement.GetProperty("decision").GetString()=="ready","Ready binds exact reservation and revision");
        int oldCount=local.Sent.Count;var delayed=local.Sent[^1];
        local.SwitchForFixture(Guid.NewGuid());delayed.Reply("{}");
        assert(local.Sent.Count==oldCount&&local.RankedSample==null,"old bearer completion cannot update another account");
        var remote=new OnlineClient("https://example.invalid/hokmnameh",actor);At(30);remote.ToggleRankedPlayerStatus();remote.Sent[^1].Reply(Json(Idle()));
        remote.RankedJoinSolo();remote.RankedCreateDuo();assert(remote.Sent.Count==1,"nonlocal endpoint remains read-only despite valid status");
        var partyClient=new OnlineClient("http://localhost:5081/hokmnameh",actor);At(40);partyClient.ToggleRankedPlayerStatus();
        var party=Idle();party.party=new(){partyId=Guid.NewGuid().ToString("D"),version=3,isLeader=true,hasPartner=true,canQueue=true,canLeave=true};
        partyClient.Sent[^1].Reply(Json(party));partyClient.RankedQueueDuo();
        using var duo=JsonDocument.Parse(partyClient.Sent[^1].Body);
        assert(partyClient.Sent[^1].Path.EndsWith("/party/"+party.party.partyId+"/queue")&&duo.RootElement.GetProperty("expectedVersion").GetInt64()==3,
            "local intact Duo queue binds current party version");
        var cancelClient=new OnlineClient("http://localhost:5081/hokmnameh",actor);At(50);
        cancelClient.ToggleRankedPlayerStatus();cancelClient.Sent[^1].Reply(Json(queued));cancelClient.RankedCancel();
        assert(cancelClient.Sent[^1].Method=="DELETE"&&cancelClient.Sent[^1].Path.EndsWith("/tickets/"+ticket)&&
            cancelClient.Sent[^1].Body==null,"valid own queue cancels exact ticket, no MMR or peer data");
        var cmd=cancelClient.Sent[^1];cmd.HttpFailure(409);cmd.Error();
        assert(cancelClient.RankedPending&&cancelClient.RankedNotice.Contains("changed")&&cancelClient.Sent[^1].Method=="GET",
            "409 cancel conflict is not a success and triggers authoritative refresh");
        var refresh=cancelClient.Sent[^1];refresh.Error();
        assert(cancelClient.RankedSample==null&&!cancelClient.RankedQueue.CanCancel&&!cancelClient.RankedReady.CanAnswer&&
            !cancelClient.RankedPending,"disconnected/failed refresh removes actionable state");
        int sent=cancelClient.Sent.Count;cancelClient.RankedCancel();cancelClient.RankedJoinSolo();
        assert(cancelClient.Sent.Count==sent,"network loss never retries a gameplay command automatically");
        At(54);cancelClient.PumpRankedPlayerStatus();cancelClient.Sent[^1].Reply(Json(Idle()));
        assert(cancelClient.RankedSample?.queue.state=="idle","reconnect uses new authoritative own snapshot");
        Console.WriteLine("PASS: runtime ranked request glue headless compile, exact bodies, refresh, stale and identity fences");
    }
}
