using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using LinkBridge.Core;

internal static class MirrorUpdateTest
{
    private static readonly Version Version = new(0,4,50);
    private static readonly Version Older = new(0,4,49);
    private const string Windows = "LinkBridge-Windows-x64.exe";
    private const string Android = "LinkBridge-Android-arm64.apk";
    private const string IOS = "LinkBridge-iOS-unsigned.ipa";
    private static readonly byte[] Data = [1,2,3,4,5];
    private static readonly string Hash = Convert.ToHexString(SHA256.HashData(Data)).ToLowerInvariant();

    private sealed record Asset(string name,string browser_download_url,string digest,long size);
    private static Asset[] Assets(bool mirror)=>new[]{Windows,Android,IOS}.Select(platform=>{
        string name=UpdateService.VersionedName(platform,Version);
        var url=mirror?UpdateService.MirrorAsset(Version,name):UpdateService.GitHubAsset(Version,name);
        return new Asset(name,url.AbsoluteUri,"sha256:"+Hash,Data.Length);
    }).ToArray();
    private static string Feed(Asset[] assets)=>JsonSerializer.Serialize(new[]{new{draft=false,tag_name=$"v{Version}-preview",assets}});
    private static void Assert(bool okay,string reason){if(!okay)throw new Exception("Mirror test: "+reason);}
    private static void Invalid(string json){
        try {UpdateService.Select(json,Older,Windows,mirror:true);throw new Exception("Invalid mirror accepted");}
        catch(InvalidDataException){}
    }

    public static async Task RunAsync(){
        var assets=Assets(true);
        var mirror=Feed(assets);
        var github=Feed(Assets(false));
        foreach(var p in new[]{Windows,Android,IOS}){
            var result=UpdateService.Select(mirror,Older,p,mirror:true);
            Assert(result!=null&&result.Size==Data.Length&&result.Sha256==Hash&&UpdateService.IsMirrorAsset(result,p),"all platforms");
        }
        Assert(UpdateService.Select(mirror,Version,Windows,mirror:true)==null,"equal mirror version");
        Invalid(Feed(assets[..2]));Invalid(Feed([..assets,assets[0]]));Invalid("[]");
        foreach(var bad in new[]{
            assets[0] with {browser_download_url=assets[0].browser_download_url.Replace("https://","http://")},
            assets[0] with {browser_download_url=assets[0].browser_download_url.Replace("hengnuoan.cn","hengnuoan.cn.evil.org")},
            assets[0] with {browser_download_url=assets[0].browser_download_url.Replace("hengnuoan.cn","user@hengnuoan.cn")},
            assets[0] with {browser_download_url=assets[0].browser_download_url+"?key=bad"},
            assets[0] with {browser_download_url=assets[0].browser_download_url+"#fragment"},
            assets[0] with {browser_download_url=assets[0].browser_download_url.Replace("/updates/","/other/")},
            assets[0] with {browser_download_url=assets[0].browser_download_url.Replace("v0.4.50-preview","v0.4.51-preview")},
            assets[0] with {digest="sha256:not-a-hash"},
            assets[0] with {size=UpdateDownloadService.MaxPackageBytes+1}
        }) Invalid(Feed([bad,assets[1],assets[2]]));

        var feeds=new List<string>();
        var selected=await UpdateService.CheckFeedsAsync((uri,_)=>{
            feeds.Add(uri.AbsoluteUri);return Task.FromResult(mirror);
        },Version,Windows,CancellationToken.None);
        Assert(selected==null&&feeds.SequenceEqual(new[]{UpdateService.MirrorFeed}),"up-to-date mirror avoids GitHub");
        feeds.Clear();
        selected=await UpdateService.CheckFeedsAsync((uri,_)=>{
            feeds.Add(uri.AbsoluteUri);
            return Task.FromResult(uri.AbsoluteUri==UpdateService.MirrorFeed?Feed(assets[..2]):github);
        },Older,Windows,CancellationToken.None);
        Assert(selected!=null&&UpdateService.IsGitHubAsset(selected,Windows)&&
            feeds.SequenceEqual(new[]{UpdateService.MirrorFeed,UpdateService.RawFeed}),"invalid mirror falls back to raw");
        feeds.Clear();
        selected=await UpdateService.CheckFeedsAsync((uri,_)=>{
            feeds.Add(uri.AbsoluteUri);
            if(uri.AbsoluteUri==UpdateService.Api)return Task.FromResult(github);
            throw new HttpRequestException("unavailable");
        },Older,Windows,CancellationToken.None);
        Assert(selected!=null&&feeds.SequenceEqual(new[]{UpdateService.MirrorFeed,UpdateService.RawFeed,UpdateService.Api}),"network failover to API");

        var update=UpdateService.Select(mirror,Older,Windows,mirror:true)!;
        var attempts=new List<Uri>();
        var root=Path.Combine(Path.GetTempPath(),"lb-mirror-"+Guid.NewGuid().ToString("N"));
        try{
            var result=await UpdateDownloadService.DownloadWithFallbackAsync(update,Windows,(uri,token)=>{
                attempts.Add(uri);
                if(uri.Host=="hengnuoan.cn")throw new HttpRequestException("mirror unavailable");
                return UpdateDownloadService.WriteVerifiedAsync(new MemoryStream(Data),root,
                    update.Download.Segments.Last(),update.Size,update.Sha256,null,token);
            },CancellationToken.None);
            Assert(File.ReadAllBytes(result).SequenceEqual(Data)&&attempts.SequenceEqual(new[]{update.Download,UpdateService.GitHubAsset(Version,update.Download.Segments.Last())}),"network-only package failover verifies original bytes");
            attempts.Clear();
            try{
                await UpdateDownloadService.DownloadWithFallbackAsync(update,Windows,(uri,token)=>{
                    attempts.Add(uri);
                    return UpdateDownloadService.WriteVerifiedAsync(new MemoryStream(new byte[Data.Length]),root,update.Download.Segments.Last(),update.Size,update.Sha256,null,token);
                },CancellationToken.None);
                throw new Exception("Bad mirror bytes accepted");
            }catch(InvalidDataException){}
            Assert(attempts.Count==1&&File.ReadAllBytes(result).SequenceEqual(Data),"integrity error never silently falls back");
            Assert(!UpdateDownloadService.IsTrustedDownloadUri(new Uri("https://evil.githubusercontent.com/file"))&&
                !UpdateDownloadService.IsTrustedDownloadUri(new Uri("https://release-assets.githubusercontent.com/file#frag"))&&
                UpdateDownloadService.IsTrustedDownloadUri(new Uri("https://release-assets.githubusercontent.com/file?token=signed")),"redirect host allowlist");
        }finally{if(Directory.Exists(root))Directory.Delete(root,true);}
        Console.WriteLine("PASS: China mirror all-platform gate, exact URLs, raw/API failover, original-digest package verification, no fallback on integrity error.");
    }
}
