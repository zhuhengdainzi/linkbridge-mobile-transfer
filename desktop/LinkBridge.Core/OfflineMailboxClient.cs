using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LinkBridge.Core;

/// <summary>Versioned private mailbox. The relay receives only independent per-peer auth tokens and opaque AES-GCM parts.</summary>
public sealed record OfflinePeer(string Id, string Auth, string Key)
{
    public static OfflinePeer Derive(string pairingKey,string credential)
    {
        credential=credential.ToLowerInvariant();
        byte[] secret=Encoding.UTF8.GetBytes(pairingKey);
        string Hex(byte[] data)=>Convert.ToHexString(data).ToLowerInvariant();
        string DeriveValue(string purpose)=>Hex(HMACSHA256.HashData(secret,Encoding.UTF8.GetBytes("LinkBridge mailbox "+purpose+" v1:"+credential)));
        return new(PhoneDirectory.DeviceId(credential),DeriveValue("auth"),DeriveValue("encryption"));
    }
    public bool IsValid=>OfflineMailboxClient.IsHex(Id,64)&&OfflineMailboxClient.IsHex(Auth,64)&&OfflineMailboxClient.IsHex(Key,64);
}

public sealed class OfflineMailboxClient : IDisposable
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public const int PartSize=1024*1024;
    public const int Overhead=28;
    public sealed record Manifest(string Id,int Parts,long TotalBytes,int[] Received,bool Committed,bool Acked,DateTimeOffset CreatedAt,DateTimeOffset ExpiresAt);
    internal readonly string Room;
    private readonly string hostAuth;
    private readonly Uri origin;
    private readonly HttpClient http;
    internal static bool IsHex(string? value,int length)=>value is not null&&value.Length==length&&value.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    public OfflineMailboxClient(Uri endpoint,string room,string hostAuth,HttpMessageHandler? handler=null)
    {
        if((endpoint.Scheme!="wss"&&!(endpoint.Scheme=="ws"&&endpoint.IsLoopback))||!IsHex(room,64)||!IsHex(hostAuth,64)||
            !string.IsNullOrEmpty(endpoint.UserInfo)||!string.IsNullOrEmpty(endpoint.Query)||!string.IsNullOrEmpty(endpoint.Fragment)||
            endpoint.AbsolutePath is not ("/" or "/linkbridge" or "/linkbridge/"))throw new ArgumentException("Invalid offline endpoint");
        Room=room;this.hostAuth=hostAuth;
        origin=new UriBuilder(endpoint){Scheme=endpoint.Scheme=="wss"?"https":"http",Port=endpoint.IsDefaultPort?-1:endpoint.Port,
            Path=endpoint.AbsolutePath.TrimEnd('/')+"/v2/offline/"+room+"/"}.Uri;
        http=new HttpClient(handler??new HttpClientHandler{AllowAutoRedirect=false}){Timeout=TimeSpan.FromSeconds(45)};
    }
    private async Task<HttpResponseMessage> Request(HttpMethod method,string path,string auth,HttpContent? body,CancellationToken ct,string? registration=null,bool headerOnly=false)
    {
        using var req=new HttpRequestMessage(method,new Uri(origin,path));
        req.Headers.Authorization=new AuthenticationHeaderValue("Bearer",auth);
        if(registration is not null)req.Headers.Add("X-LinkBridge-Host",registration);
        req.Content=body;
        var response=await http.SendAsync(req,headerOnly?HttpCompletionOption.ResponseHeadersRead:HttpCompletionOption.ResponseContentRead,ct);
        if(!response.IsSuccessStatusCode){
            var status=response.StatusCode;response.Dispose();
            throw new HttpRequestException("Offline mailbox HTTP "+(int)status,null,status);
        }
        return response;
    }
    public async Task RegisterHostAsync(string code,CancellationToken ct)
    {
        using var response=await Request(HttpMethod.Post,"host",code,null,ct,hostAuth);
    }
    public async Task RegisterPeerAsync(OfflinePeer peer,CancellationToken ct)
    {
        if(!peer.IsValid)throw new InvalidDataException("Invalid mailbox peer");
        using var response=await Request(HttpMethod.Put,$"peers/{peer.Id}",hostAuth,JsonContent.Create(new{auth=peer.Auth}),ct);
    }
    private static string PathFor(OfflinePeer peer,string direction,string? id=null)
    {
        if(!peer.IsValid||direction is not ("h2p" or "p2h")||(id is not null&&!IsHex(id,32)))throw new InvalidDataException("Invalid mailbox route");
        return $"peers/{peer.Id}/{direction}"+(id is null?"":"/"+id);
    }
    private static Manifest Check(Manifest? m,string? expected=null)
    {
        if(m is null||!IsHex(m.Id,32)||(expected is not null&&m.Id!=expected)||m.Parts<1||m.Parts>513||
            m.TotalBytes<Overhead||m.TotalBytes>TransferStore.MaxFileBytes+PartSize+513L*Overhead||
            m.Received is null||m.Received.Any(i=>i<0||i>=m.Parts)||m.Received.Distinct().Count()!=m.Received.Length||
            m.Acked&&!m.Committed)throw new InvalidDataException("Invalid mailbox manifest");
        return m;
    }
    private async Task<Manifest> ManifestRequest(HttpMethod method,string path,string id,HttpContent? body,CancellationToken ct)
    {
        using var res=await Request(method,path,hostAuth,body,ct);
        return Check(await res.Content.ReadFromJsonAsync<Manifest>(Json,ct),id);
    }
    public async Task<Manifest?> GetAsync(OfflinePeer peer,string dir,string id,CancellationToken ct)
    {
        try{return await ManifestRequest(HttpMethod.Get,PathFor(peer,dir,id),id,null,ct);}
        catch(HttpRequestException e) when(e.StatusCode==HttpStatusCode.NotFound){return null;}
    }
    public async Task<Manifest[]> ListIncomingAsync(OfflinePeer peer,CancellationToken ct)
    {
        using var res=await Request(HttpMethod.Get,PathFor(peer,"p2h"),hostAuth,null,ct);
        var items=await res.Content.ReadFromJsonAsync<Manifest[]>(Json,ct)??throw new InvalidDataException("Invalid mailbox list");
        if(items.Length>4096)throw new InvalidDataException("Oversized mailbox list");
        return items.Select(m=>Check(m)).Where(m=>m.Committed&&!m.Acked).ToArray();
    }
    public async Task<Manifest> UploadAsync(OfflinePeer peer,TransferItem item,string? file,Action<long>? progress,CancellationToken ct)
    {
        // Keep encrypted metadata stable across restarts and preview generation. The preview can still be fetched over direct HTTPS.
        var wire=item with {PreviewSha256=null,DurationSeconds=null,SenderId=null,SenderName=null};
        byte[] metadata=JsonSerializer.SerializeToUtf8Bytes(wire,Json);
        if(metadata.Length>PartSize||item.Direction!="pc"||!IsHex(item.Id,32)||item.Size<0||item.Size>TransferStore.MaxFileBytes||item.Kind is not ("file" or "text"))
            throw new InvalidDataException("Invalid outgoing mailbox item");
        if(item.Kind=="text"&&item.Size!=0)throw new InvalidDataException("Invalid outgoing text");
        int parts=1+(int)((item.Size+PartSize-1)/PartSize);
        long total=metadata.Length+item.Size+(long)Overhead*parts;
        var path=PathFor(peer,"h2p",item.Id);
        await using var input=item.Kind=="file"?
            new FileStream(file??throw new InvalidDataException("Missing local payload"),FileMode.Open,FileAccess.Read,FileShare.Read,PartSize,true):null;
        if(input is not null){
            if(input.Length!=item.Size||!Convert.ToHexString(await SHA256.HashDataAsync(input,ct)).Equals(item.Sha256,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Stored file has wrong length or hash");
            input.Position=0;
        }
        var m=await ManifestRequest(HttpMethod.Put,path,item.Id,JsonContent.Create(new{parts,totalBytes=total}),ct);
        if(m.Parts!=parts||m.TotalBytes!=total)throw new InvalidDataException("Mailbox manifest conflicts with existing item");
        if(m.Committed)return m;
        var received=m.Received.ToHashSet();
        async Task SendPart(int index,ReadOnlyMemory<byte> plain)
        {
            if(received.Contains(index))return;
            byte[] encrypted=Encrypt(peer,"h2p",item.Id,index,plain.Span);
            using var content=new ByteArrayContent(encrypted);
            content.Headers.ContentType=new MediaTypeHeaderValue("application/octet-stream");
            using var res=await Request(HttpMethod.Put,path+"/parts/"+index,hostAuth,content,ct);
        }
        await SendPart(0,metadata);
        if(input is not null)
        {
            byte[] data=new byte[PartSize];
            long sent=0;
            for(int i=1;i<parts;i++)
            {
                int length=(int)Math.Min(PartSize,item.Size-sent);
                await input.ReadExactlyAsync(data.AsMemory(0,length),ct);
                await SendPart(i,data.AsMemory(0,length));
                sent+=length; progress?.Invoke(sent);
            }
            // Verify original persisted payload as well before cloud commit.
            input.Position=0;
            if(!Convert.ToHexString(await SHA256.HashDataAsync(input,ct)).Equals(item.Sha256,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Stored file hash changed");
        }
        m=await ManifestRequest(HttpMethod.Post,path+"/commit",item.Id,null,ct);
        if(!m.Committed)throw new InvalidDataException("Mailbox commit was not confirmed");
        return m;
    }
    private async Task<byte[]> ReceivePartAsync(OfflinePeer peer,Manifest manifest,int index,CancellationToken ct)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(45));
        ct=deadline.Token;
        using var res=await Request(HttpMethod.Get,PathFor(peer,"p2h",manifest.Id)+"/parts/"+index,hostAuth,null,ct,headerOnly:true);
        if(res.Content.Headers.ContentLength is long length&&(length<Overhead||length>PartSize+Overhead))throw new InvalidDataException("Invalid mailbox part length");
        await using var input=await res.Content.ReadAsStreamAsync(ct);
        byte[] packet=new byte[PartSize+Overhead+1];int read=0;
        while(read<packet.Length){int n=await input.ReadAsync(packet.AsMemory(read),ct);if(n==0)break;read+=n;}
        if(read<Overhead||read>PartSize+Overhead)throw new InvalidDataException("Invalid mailbox part length");
        return Decrypt(peer,"p2h",manifest.Id,index,packet.AsSpan(0,read));
    }
    public async Task ImportAsync(OfflinePeer peer,Manifest manifest,TransferStore store,CancellationToken ct)
    {
        var metadata=await ReceivePartAsync(peer,manifest,0,ct);
        var item=JsonSerializer.Deserialize<TransferItem>(metadata,Json)??throw new InvalidDataException("Missing mailbox metadata");
        if(item.Id!=manifest.Id||item.Direction!="phone"||item.SenderId is not null||item.SenderName is not null)throw new InvalidDataException("Invalid incoming mailbox metadata");
        item=item with{PreviewSha256=null,DurationSeconds=null};
        store.ValidateIncoming(item);
        int expected=1+(int)((item.Size+PartSize-1)/PartSize);
        if(manifest.Parts!=expected||manifest.TotalBytes!=metadata.Length+item.Size+(long)Overhead*expected)throw new InvalidDataException("Mailbox size mismatch");
        // A direct delivery can precede cloud import. Verify matching payload rather than replace it.
        if(!store.HasIncoming(item))
        {
            if(item.Kind=="text")await store.ImportIncomingAsync(item,null,ct);
            else
            {
                string temp=Path.Combine(store.DirectoryPath,"offline-"+item.Id+"-"+Guid.NewGuid().ToString("N")+".part");
                try{
                    await using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None,PartSize,true)){
                        long bytes=0;
                        for(int i=1;i<expected;i++){
                            byte[] plain=await ReceivePartAsync(peer,manifest,i,ct);
                            if(plain.LongLength!=Math.Min(PartSize,item.Size-bytes))throw new InvalidDataException("Incorrect mailbox part size");
                            await output.WriteAsync(plain,ct);bytes+=plain.Length;
                        }
                        await output.FlushAsync(ct);
                    }
                    await using(var source=File.OpenRead(temp))await store.ImportIncomingAsync(item,source,ct);
                }finally{if(File.Exists(temp))File.Delete(temp);}
            }
        }
        var receipt=await ManifestRequest(HttpMethod.Post,PathFor(peer,"p2h",item.Id)+"/ack",item.Id,null,ct);
        if(!receipt.Acked)throw new InvalidDataException("Receipt not confirmed");
    }
    internal byte[] Encrypt(OfflinePeer peer,string dir,string id,int index,ReadOnlySpan<byte> plain)
    {
        byte[] result=new byte[plain.Length+Overhead];
        RandomNumberGenerator.Fill(result.AsSpan(0,12));
        using var cipher=new AesGcm(Convert.FromHexString(peer.Key),16);
        cipher.Encrypt(result.AsSpan(0,12),plain,result.AsSpan(12,plain.Length),result.AsSpan(12+plain.Length,16),Aad(peer,dir,id,index));
        return result;
    }
    internal byte[] Decrypt(OfflinePeer peer,string dir,string id,int index,ReadOnlySpan<byte> packet)
    {
        if(packet.Length<Overhead||packet.Length>PartSize+Overhead)throw new InvalidDataException("Invalid encrypted part");
        byte[] plain=new byte[packet.Length-Overhead];
        using var cipher=new AesGcm(Convert.FromHexString(peer.Key),16);
        cipher.Decrypt(packet[..12],packet.Slice(12,plain.Length),packet[^16..],plain,Aad(peer,dir,id,index));
        return plain;
    }
    private byte[] Aad(OfflinePeer peer,string dir,string id,int index)=>Encoding.UTF8.GetBytes($"LinkBridge offline v1:{Room}:{peer.Id}:{dir}:{id}:{index}");
    public void Dispose()=>http.Dispose();
}
