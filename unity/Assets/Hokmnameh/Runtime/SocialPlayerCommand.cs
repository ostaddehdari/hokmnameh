#nullable disable
using System;
using UnityEngine;
namespace Hokmnameh.Unity
{
    // Command factory binds an explicit user action to the exact fresh source
    // response, version and public alias. No guessed IDs, arbitrary URLs,
    // retry, points/economy changes or automatic opt-in.
    internal sealed class SocialPlayerCommand
    {
        [Serializable] private sealed class FriendBody{public long expectedVersion;public string action;}
        [Serializable] private sealed class ClubBody{public long expectedVersion;public string action,invitationId;}
        [Serializable] private sealed class SimpleClubBody{public long expectedVersion;public string action;}
        [Serializable] private sealed class InviteBody{public long expectedVersion;public string action,publicProfileId;}
        [Serializable] private sealed class ConsentBody{public bool enabled;}
        internal readonly SocialPlayerData Source;
        internal readonly string Method,Path,Json,Label;
        internal readonly SocialPlayerQuery After;
        private SocialPlayerCommand(SocialPlayerData source,string method,string path,string json,string label,SocialPlayerQuery after)
        {Source=source;Method=method;Path=path;Json=json;Label=label;After=after;}
        internal static SocialPlayerCommand Friend(SocialPlayerData data,string action)
        {
            var r=data?.Relationship;
            if(data?.Query.Page!=SocialPlayerPage.Relationship||r?.Valid(true)!=true||!SocialPlayerData.Same(r.publicProfileId,data.Query.Key))return null;
            string label=null;
            if(r.blockedByMe){if(action=="unblock")label="Unblock";}
            else if(action=="block")label="Block";
            else if(r.connection=="none"&&action=="request")label="Request";
            else if(r.connection=="incoming"&&action=="accept")label="Accept";
            else if(r.connection=="incoming"&&action=="decline")label="Decline";
            else if(r.connection=="outgoing"&&action=="cancel")label="Cancel request";
            else if(r.connection=="friends"&&action=="remove")label="Remove friend";
            if(label==null)return null;
            return new SocialPlayerCommand(data,"POST",data.Query.Path+"/action",
                JsonUtility.ToJson(new FriendBody{expectedVersion=r.version,action=action}),label,
                action=="request"||action=="accept"?data.Query.Again():SocialPlayerQuery.List(SocialPlayerPage.Friends));
        }
        internal static SocialPlayerCommand Consent(SocialPlayerData data,bool enabled)
        {
            if(data?.Query.Page!=SocialPlayerPage.ClubConsent||data.Consent?.known!=true||data.Consent.enabled==enabled)return null;
            return new SocialPlayerCommand(data,"PUT",data.Query.Path,JsonUtility.ToJson(new ConsentBody{enabled=enabled}),
                enabled?"Enable club pilot":"Withdraw consent",data.Query.Again());
        }
        internal static SocialPlayerCommand CreateClub(SocialPlayerData data)
        {
            if(data?.Query.Page!=SocialPlayerPage.ClubConsent||data.Consent?.known!=true||!data.Consent.enabled)return null;
            return new SocialPlayerCommand(data,"POST","/api/v1/social/clubs",null,"Create club",SocialPlayerQuery.List(SocialPlayerPage.Clubs));
        }
        internal static SocialPlayerCommand Invite(SocialPlayerData data,string alias)
        {
            var c=data?.Club;
            if(data?.Query.Page!=SocialPlayerPage.Club||c?.Valid()!=true||c.role!="leader"||
                !SocialPlayerData.Same(c.clubId,data.Query.Key)||!SocialPlayerData.Alias(alias))return null;
            return new SocialPlayerCommand(data,"POST",data.Query.Path+"/action",JsonUtility.ToJson(new InviteBody{
                expectedVersion=c.version,action="invite",publicProfileId=alias}),"Invite friend",data.Query.Again());
        }
        internal static SocialPlayerCommand Club(SocialPlayerData data,string action)
        {
            var c=data?.Club;
            if(data?.Query.Page!=SocialPlayerPage.Club||c?.Valid()!=true||!SocialPlayerData.Same(c.clubId,data.Query.Key))return null;
            bool invite=c.role=="invitee";
            string label=invite&&action=="accept"?"Accept":invite&&action=="decline"?"Decline":
                !invite&&action=="leave"?"Leave club":null;
            if(label==null)return null;
            string body=invite?JsonUtility.ToJson(new ClubBody{expectedVersion=c.version,action=action,invitationId=c.invitationId}):
                JsonUtility.ToJson(new SimpleClubBody{expectedVersion=c.version,action=action});
            return new SocialPlayerCommand(data,"POST",data.Query.Path+"/action",body,label,
                action=="accept"?data.Query.Again():SocialPlayerQuery.List(SocialPlayerPage.Clubs));
        }
    }
}
