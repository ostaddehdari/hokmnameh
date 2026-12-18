using System.Reflection;
using System.Buffers.Binary;
using System.Security.Cryptography;
using Hokmnameh.Unity;

internal static class PresentationAssetSmoke
{
    private sealed class Handle:IDisposable
    {
        public int Releases;
        public Action? OnRelease;
        public void Dispose(){Releases++;OnRelease?.Invoke();}
    }
    private static void BundleGraph(Action<bool,string> assert)
    {
        const string key="hokm.local.royal.preview",asset="Assets/Hokmnameh/Art/fixture.png";
        const string root="/fixture/StreamingAssets/aa",apk="jar:file:///data/app/~~fixture==/base.apk!/assets/aa";
        var approved=new[]{"Android/portrait.bundle","Android/shared.bundle","Android/material.bundle"};
        LocalBundleLocation[] Graph(string prefix)=>new[]{
            new LocalBundleLocation(key,asset,LocalBundleGraphPolicy.AssetProvider,new[]{1,3}),
            new LocalBundleLocation("ignored",prefix+"/"+approved[0],LocalBundleGraphPolicy.BundleProvider,new[]{2}),
            new LocalBundleLocation("ignored",prefix+"/"+approved[1],LocalBundleGraphPolicy.BundleProvider,Array.Empty<int>()),
            new LocalBundleLocation("ignored",prefix+"/"+approved[2],LocalBundleGraphPolicy.BundleProvider,new[]{2})};
        bool Check(string path,LocalBundleLocation[] nodes,string[]? allowed=null,string expected=asset)=>
            LocalBundleGraphPolicy.Valid(path,key,expected,allowed??approved,nodes);
        foreach(string path in new[]{root,apk,"C:/Build Folder/StreamingAssets/aa","file:///C:/Build/StreamingAssets/aa"})
            assert(Check(path,Graph(path)),"exact trusted local roots and shared transitive dependency shape");
        foreach(string path in new[]{"https://host/StreamingAssets/aa","file://host/StreamingAssets/aa",
            "//host/StreamingAssets/aa","/fixture/../StreamingAssets/aa","jar:file:///data/app/base.apk!/assets/aa?query",
            "jar:file://host/base.apk!/assets/aa","/fixture/%2e%2e/StreamingAssets/aa"})
            assert(!Check(path,Graph(path)),"remote or ambiguous root blocked");
        foreach(string id in new[]{"https://host/a.bundle",root+"-evil/"+approved[0],
            root+"/../portrait.bundle",root+"/Android/%2e%2e/portrait.bundle",root+"/"+approved[0]+"?x",
            root+"/Android/Portrait.bundle",root+"/"+approved[1]})
        {
            var graph=Graph(root);graph[1]=new("ignored",id,LocalBundleGraphPolicy.BundleProvider,new[]{2});
            assert(!Check(root,graph),"exact transitive path and distinct identity required");
        }
        var remote=Graph(root);remote[2]=new("ignored","https://host/shared.bundle",LocalBundleGraphPolicy.BundleProvider,Array.Empty<int>());
        assert(!Check(root,remote),"deep descendant cannot download");
        var custom=Graph(root);custom[2]=new("ignored",root+"/"+approved[1],"CustomProvider",Array.Empty<int>());
        assert(!Check(root,custom),"unexpected provider identifier blocked");
        var cycle=Graph(root);cycle[2]=new("ignored",root+"/"+approved[1],LocalBundleGraphPolicy.BundleProvider,new[]{1});
        assert(!Check(root,cycle),"transitive cycle blocked");
        var orphan=Graph(root);orphan[0]=new(key,asset,LocalBundleGraphPolicy.AssetProvider,new[]{1});
        assert(!Check(root,orphan),"unreachable bundle blocked");
        foreach(int[] edges in new[]{new[]{1,1,3},new[]{99},new[]{0},Array.Empty<int>()})
        {
            var graph=Graph(root);graph[0]=new(key,asset,LocalBundleGraphPolicy.AssetProvider,edges);
            assert(!Check(root,graph),"invalid root edge/duplicate blocked");
        }
        var wrongAsset=Graph(root);wrongAsset[0]=new(key,"Assets/Hokmnameh/Art/other.png",LocalBundleGraphPolicy.AssetProvider,new[]{1,3});
        assert(!Check(root,wrongAsset)&&!Check(root,Graph(root),new[]{approved[0],approved[0],approved[2]}),
            "exact reviewed asset and unique complete bundle set");
        // Case-exact catalog paths must remain distinct on both Android and
        // case-insensitive developer filesystems; no file/directory conflicts.
        LocalBundleLocation[] WithPaths(string prefix,string[] paths)
        {
            var graph=Graph(prefix);
            for(int i=1;i<graph.Length;i++)
                graph[i]=new("ignored",prefix+"/"+paths[i-1],LocalBundleGraphPolicy.BundleProvider,
                    i==2?Array.Empty<int>():new[]{2});
            return graph;
        }
        foreach(string prefix in new[]{root,"C:/Build/StreamingAssets/aa",apk})
        {
            foreach(string[] names in new[]{
                new[]{"Android/portrait.bundle","Android/Portrait.bundle","Android/material.bundle"},
                new[]{"Android/portrait.bundle","android/PORTRAIT.bundle/shared.bundle","Android/material.bundle"},
                new[]{"Android/portrait.bundle","android/shared.bundle","Android/material.bundle"},
                new[]{"Android/Art/portrait.bundle","Android/art/shared.bundle","Android/material.bundle"},
                new[]{"Android/portrait.bundle/shared.bundle","android/PORTRAIT.bundle","Android/material.bundle"},
                new[]{"Android/Art/portrait.bundle","Android/Art/shared.bundle","android/Other/material.bundle"},
                new[]{"Android/CON.bundle","Android/shared.bundle","Android/material.bundle"},
                new[]{"Android/AuX/portrait.bundle","Android/shared.bundle","Android/material.bundle"},
                new[]{"COM1.bundle","Android/shared.bundle","Android/material.bundle"},
                new[]{"Android/LPT9.foo.bundle","Android/shared.bundle","Android/material.bundle"}})
                assert(!Check(prefix,WithPaths(prefix,names),names),"portable aliases, device names and file-directory conflict blocked");
            var good=new[]{"Android/portrait.bundle","Android/portrait2.bundle","Android/material.bundle"};
            assert(Check(prefix,WithPaths(prefix,good),good),"distinct portable bundle names remain accepted");
            var sameDirectory=new[]{"Android/Art/portrait.bundle","Android/Art/shared.bundle","Android/Material/material.bundle"};
            assert(Check(prefix,WithPaths(prefix,sameDirectory),sameDirectory),"same-spelling shared nested directory accepted");
        }
        foreach(string badRoot in new[]{"C:/Build/CON/StreamingAssets/aa","file:///C:/NUL.txt/StreamingAssets/aa",
            "C:/COM\u00b9/StreamingAssets/aa","C:/AUX .txt/StreamingAssets/aa"})
            assert(!Check(badRoot,Graph(badRoot)),"reserved device root blocked in desktop Windows path");
        Console.WriteLine("PASS: S06-W01-T01 graph and build inventory agree on exact ancestor spelling and role; synthetic only");
        Console.WriteLine("PASS: S06-W01-T01 portable local bundle path identity, file-directory and reserved-device fences; synthetic only");
        var supplied=new[]{1,3};var frozen=Graph(root);frozen[0]=new(key,asset,LocalBundleGraphPolicy.AssetProvider,supplied);
        supplied[0]=99;assert(Check(root,frozen),"location edge snapshot detached from provider array mutation");
        Console.WriteLine("PASS: S06-W01-T01 exact local bundle path, full dependency graph and provider identifier fences; synthetic only");
    }
    internal static void Run(Action<bool,string> assert)
    {
        BundleGraph(assert);
        assert(LegacyPersianLinePolicy.WholeRun(8,8,1,true)&&
            LegacyPersianLinePolicy.WholeRun(8,9,1,true),"complete one-line visual run is eligible");
        foreach(var sample in new[]{(8,8,2,true),(8,7,1,true),(8,8,0,true),(8,8,1,false),(0,0,1,true)})
            assert(!LegacyPersianLinePolicy.WholeRun(sample.Item1,sample.Item2,sample.Item3,sample.Item4),
                "wrapped, truncated, absent or out-of-rect visual run is ineligible");
        Console.WriteLine("PASS: S06-W01-T01/S06-W01-T02 shaped whole-line visibility policy; synthetic only");
        const string key="hokm.local.royal.preview";
        var lease=new LocalScreenAssetLease<string>(new[]{key});
        var old=lease.Begin(key);var oldHandle=new Handle();
        assert(lease.Attach(old,oldHandle),"attach local screen resource");
        var current=lease.Begin(key);var live=new Handle();
        assert(oldHandle.Releases==1&&!lease.Complete(old,"old",_=>throw new Exception("stale published")),
            "new screen cancels old resource and ignores obsolete completion");
        assert(lease.Attach(current,live)&&!lease.Attach(current,live)&&live.Releases==0,"one owner per handle");
        var duplicate=new Handle();
        assert(!lease.Attach(current,duplicate)&&!lease.Attach(current,duplicate)&&duplicate.Releases==1,
            "unexpected second handle released exactly once across duplicate rejection");
        var other=new LocalScreenAssetLease<string>(new[]{key});
        var otherTicket=other.Begin(key);
        assert(!other.Attach(otherTicket,live)&&live.Releases==0,"another lease cannot dispose a transferred handle");
        assert(!other.Attach(otherTicket,duplicate)&&duplicate.Releases==1,"rejected handle is not reissued on a new lease");
        var wrong=new Handle();
        assert(!other.Attach(current,wrong)&&!other.Attach(current,wrong)&&wrong.Releases==1,
            "a newly transferred but foreign-ticket handle is released once");
        other.Close();
        int publishes=0;
        assert(lease.Complete(current,"asset",_=>publishes++)&&!lease.Complete(current,"again",_=>publishes++)&&publishes==1,
            "only one current completion is published");
        lease.Close();lease.Close();
        assert(live.Releases==1&&!lease.Complete(current,"late",_=>publishes++),"close is idempotent and late callback inert");
        var delayed=lease.Begin(key);lease.Close();var later=new Handle();
        assert(!lease.Attach(delayed,later)&&later.Releases==1&&!lease.Attach(delayed,later)&&later.Releases==1,
            "completion after cancellation releases late transferred handle once");
        var failure=lease.Begin(key);var failed=new Handle();lease.Attach(failure,failed);
        assert(!lease.Complete(failure,null!,_=>publishes++)&&failed.Releases==1,"failed local load releases");
        var reentrant=lease.Begin(key);var reentrantHandle=new Handle();lease.Attach(reentrant,reentrantHandle);
        assert(lease.Complete(reentrant,"asset",_=>lease.Close())&&reentrantHandle.Releases==1,"publish can close without double release");
        var previous=lease.Begin(key);
        var nestedHandle=new Handle();
        LocalScreenAssetLease<string>.Ticket? nested=null;
        var navigating=new Handle{OnRelease=()=>{nested=lease.Begin(key);lease.Attach(nested,nestedHandle);}};
        lease.Attach(previous,navigating);
        assert(lease.Begin(key)==null&&navigating.Releases==1&&nested!=null&&
            lease.Complete(nested,"newest",_=>publishes++),"reentrant disposal navigation wins without losing its handle");
        lease.Close();
        assert(nestedHandle.Releases==1&&!lease.Attach(previous,nestedHandle)&&nestedHandle.Releases==1,
            "reentrant winner still releases once; old ticket cannot reacquire it");
        var error=lease.Begin(key);var errorHandle=new Handle();lease.Attach(error,errorHandle);
        bool threw=false;
        try{lease.Complete(error,"asset",_=>throw new InvalidOperationException());}catch(InvalidOperationException){threw=true;}
        assert(threw&&errorHandle.Releases==1,"failed publication relinquishes handle");
        var failedRetire=lease.Begin(key);
        var throwing=new Handle{OnRelease=()=>throw new InvalidOperationException("provider release failure")};
        lease.Attach(failedRetire,throwing);
        bool releaseThrew=false;
        try{lease.Begin(key);}catch(InvalidOperationException){releaseThrew=true;}
        var afterFailure=new Handle();
        assert(releaseThrew&&failedRetire.Handle==null&&failedRetire.Released&&throwing.Releases==1&&
            !lease.Attach(failedRetire,afterFailure)&&afterFailure.Releases==1,"failed release is final, stale ticket cannot retain another handle");
        lease.Close();assert(throwing.Releases==1,"failed release never retried");
        var dual=lease.Begin(key);var dualHandle=new Handle{OnRelease=()=>throw new InvalidOperationException("cleanup")};
        lease.Attach(dual,dualHandle);bool both=false;
        try{lease.Complete(dual,"asset",_=>throw new ArgumentException("publication"));}
        catch(AggregateException ex){both=ex.InnerExceptions.Count==2&&ex.InnerExceptions[0] is ArgumentException&&ex.InnerExceptions[1] is InvalidOperationException;}
        assert(both&&dualHandle.Releases==1&&dual.Handle==null,"publication and cleanup errors preserved; handle detached");
        var nestedFailure=lease.Begin(key);
        LocalScreenAssetLease<string>.Ticket? nestedWinner=null;
        var winningHandle=new Handle();
        var nestedThrow=new Handle{OnRelease=()=>{nestedWinner=lease.Begin(key);lease.Attach(nestedWinner,winningHandle);throw new InvalidOperationException("nested release");}};
        lease.Attach(nestedFailure,nestedThrow);
        bool nestedError=false;try{lease.Begin(key);}catch(InvalidOperationException){nestedError=true;}
        assert(nestedError&&nestedWinner!=null&&nestedThrow.Releases==1&&lease.Complete(nestedWinner,"winner",_=>publishes++),
            "nested navigation remains current even when outer release throws");
        lease.Close();assert(winningHandle.Releases==1,"nested winner released once");
        Console.WriteLine("PASS: S06-W01-T01 local lease release exception, detached handle and nested navigation fences");
        var forbidden=lease.Begin(key);var forbiddenHandle=new Handle();lease.Attach(forbidden,forbiddenHandle);
        assert(lease.Begin("https://example.invalid/art")==null&&forbiddenHandle.Releases==1&&
            lease.Begin("hokm.local.unreviewed")==null,"unknown and remote keys cannot retain or acquire local resources");
        bool bad=false;try{_=new LocalScreenAssetLease<string>(new[]{"hokm.local...escape"});}catch(ArgumentException){bad=true;}
        assert(bad,"invalid allowlist rejected");
        Console.WriteLine("PASS: S06 local screen asset ownership, stale completion and exactly-once release (synthetic driver)");

        using var font=Assembly.GetExecutingAssembly().GetManifestResourceStream("Hokmnameh.Ui.LobbyFont");
        assert(font!=null,"bundled font binary is embedded by test project");
        using var bytes=new MemoryStream();font!.CopyTo(bytes);byte[] b=bytes.ToArray();
        assert(b.Length==60012&&Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant()==
            "49629b9ee856c6c5e695f27fd628c24ac17f6193fa809b0edb397bd9d66b0474","exact licensed local font bytes");
        int U16(int n)=>BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(n,2));
        int U32(int n)=>checked((int)BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(n,4)));
        int cmap=-1;
        for(int i=0;i<U16(4);i++){int row=12+16*i;if(b.AsSpan(row,4).SequenceEqual("cmap"u8))cmap=U32(row+8);}
        assert(cmap>=0,"font has cmap");
        int format4=-1;
        for(int i=0;i<U16(cmap+2);i++)
        {
            int row=cmap+4+8*i, offset=cmap+U32(row+4);
            if(U16(offset)==4){format4=offset;break;}
        }
        assert(format4>=0,"font has BMP Unicode cmap");
        int count=U16(format4+6)/2,end=format4+14,start=end+2*count+2,delta=start+2*count,range=delta+2*count;
        bool Has(char c)
        {
            for(int i=0;i<count;i++)
            {
                if(c<U16(start+2*i)||c>U16(end+2*i))continue;
                int offset=U16(range+2*i),d=U16(delta+2*i);
                if(offset==0)return ((c+d)&0xffff)!=0;
                int glyph=U16(range+2*i+offset+2*(c-U16(start+2*i)));
                return glyph!=0&&((glyph+d)&0xffff)!=0;
            }
            return false;
        }
        var examples=new[]{"علی","سلام","پژوهشگر","بازیکن\u200cایرانی","علی ۱۲۳","Ali علی","۳۳٫۳٪","Charge: ۲ / ۳","۱۲۳ / ۴۵","گنجینه تاج شکسته"};
        foreach(string value in examples)
        {
            assert(LegacyPersianVisual.TryShape(value,out var visual)&&visual.All(Has),"font covers sample visual glyphs");
        }
        // Exercise every supported letter in isolated and connected positions,
        // including both contextual lam-alef forms and the complete LTR alphabet.
        const string letters="ءآأؤإئابتثجحخدذرزژسشصضطظعغفقكلمنهويىةپچگکیە";
        foreach(char letter in letters)
        foreach(string value in new[]{letter.ToString(),"ب"+letter,letter+"ب","ب"+letter+"ب"})
            assert(LegacyPersianVisual.TryShape(value,out var shaped)&&shaped.All(Has),
                "font covers all supported contextual letter forms");
        foreach(char alef in "آأإا")
        foreach(string value in new[]{"ل"+alef,"بل"+alef})
            assert(LegacyPersianVisual.TryShape(value,out var ligature)&&ligature.All(Has),"font covers contextual lam-alef");
        assert("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789۰۱۲۳۴۵۶۷۸۹٠١٢٣٤٥٦٧٨٩-_./:·—–✓…٪٫٬% ".All(Has),
            "font covers complete bounded LTR grammar");
        Console.WriteLine("PASS: S06 exact bundled font checksum and contextual Unicode cmap coverage (not Unity rendering)");
    }
}
