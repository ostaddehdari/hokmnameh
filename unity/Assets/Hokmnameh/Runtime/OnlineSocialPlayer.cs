#nullable disable
using System;
namespace Hokmnameh.Unity
{
    public sealed partial class OnlineClient
    {
        internal bool ReadSocialPlayer(SocialPlayerQuery query,Action<SocialPlayerData> complete,Func<bool> current)
        {
            if(_stopped||!DevPhoneEndpointGuard.IsLocalDevelopmentUrl(_baseUrl)||query==null||
                !Guid.TryParse(_accountId,out var actor)||actor==Guid.Empty||string.IsNullOrEmpty(_token))return false;
            string account=_accountId,bearer=_token;
            bool Current()=>!_stopped&&_accountId==account&&_token==bearer&&current();
            _runner.StartCoroutine(Request("GET",query.Path,null,data=>complete(SocialPlayerData.Parse(query,data)),
                onFailure:()=>complete(null),quiet:true,isCurrent:Current));
            return true;
        }
    }
}
