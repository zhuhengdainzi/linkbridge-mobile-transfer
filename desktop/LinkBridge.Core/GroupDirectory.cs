using System.Text.Json;

namespace LinkBridge.Core;

public sealed class GroupDirectory
{
    public sealed record Definition(string Id, string Name, string[] Members);
    public sealed record Group(string Id, string Name, string[] Members, TransferStore Store);
    private readonly object gate = new();
    private readonly string root;
    private readonly PhoneDirectory phones;
    private readonly Dictionary<string, Group> groups = new();
    private sealed record Receipt(long Bytes,bool Active,bool Verified);
    private readonly Dictionary<(string Group,string Item),Dictionary<string,Receipt>> receipts=new();
    public event Action? Changed;

    public GroupDirectory(string root, PhoneDirectory phones)
    {
        this.root = root; this.phones = phones;
        Directory.CreateDirectory(root);
        string manifest=Path.Combine(root,"groups.json");
        if (!File.Exists(manifest)) return;
        foreach(var item in JsonSerializer.Deserialize<Definition[]>(File.ReadAllText(manifest))??[])
        {
            if(!ValidId(item.Id) || item.Members.Any(m=>m==PhoneDirectory.LegacyId || phones.Find(m)==null)) continue;
            var store=new TransferStore(Path.Combine(root,item.Id,"Transfers"));
            groups.Add(item.Id,new(item.Id,item.Name,item.Members,store));
            Wire(item.Id,store);
        }
    }
    private static bool ValidId(string id)=>id.Length==32 && id.All(Uri.IsHexDigit);
    private void Wire(string id,TransferStore store)
    {
        store.Changed+=()=>Changed?.Invoke();
        store.RecordsChanged+=()=>{
            var group=Find(id);
            if(group!=null)Notify(group.Members);
        };
    }
    private void Notify(IEnumerable<string> members)
    {
        foreach(var member in members.Distinct())phones.Find(member)?.NotifyRecordsChanged();
    }
    public Group[] List(){lock(gate)return groups.Values.Select(Snapshot).OrderBy(g=>g.Name).ToArray();}
    private static Group Snapshot(Group group)=>group with {Members=group.Members.ToArray()};
    public Group? Find(string id){lock(gate)return groups.TryGetValue(id,out var g)?Snapshot(g):null;}
    public Group[] ForPhone(string id)=>List().Where(g=>g.Members.Contains(id)).ToArray();
    public Group? Authorized(string id,string member)=>ValidId(id)&&Find(id) is { } g&&g.Members.Contains(member)?g:null;
    public Group Save(string? id,string name,IEnumerable<string> memberIds)
    {
        name=name.Trim();
        var members=memberIds.Distinct().ToArray();
        if(name.Length is <1 or >60 || name.Any(char.IsControl))throw new ArgumentException("群名称须为 1–60 个字符");
        if(members.Length<1 || members.Length>128 || members.Any(m=>m==PhoneDirectory.LegacyId||phones.Find(m)==null))throw new ArgumentException("请选择至少一台已配对手机");
        Group next; string[] affected;
        lock(gate)
        {
            Group? old=null;
            if(id!=null&&!groups.TryGetValue(id,out old))throw new ArgumentException("群聊不存在");
            if(old==null&&groups.Count>=128)throw new InvalidOperationException("群聊数量达到上限");
            id??=Guid.NewGuid().ToString("N");
            var store=old?.Store??new TransferStore(Path.Combine(root,id,"Transfers"));
            next=new(id,name,members,store);
            var previous=groups.Values.Where(x=>x.Id!=id).Append(next).Select(x=>new Definition(x.Id,x.Name,x.Members)).ToArray();
            var file=Path.Combine(root,"groups.json");
            File.WriteAllText(file+".tmp",JsonSerializer.Serialize(previous));
            File.Move(file+".tmp",file,true);
            groups[id]=next;
            if(old==null)Wire(id,store);
            affected=(old?.Members??[]).Concat(members).Distinct().ToArray();
        }
        Notify(affected); Changed?.Invoke();return Snapshot(next);
    }
    // The shared file is stored once; each receiving member has its own verified receipt.
    public void ReportDownload(string id,TransferItem item,string member,long bytes,bool active,bool verified=false)
    {
        Group? group;
        long completedBytes,total;
        int confirmed,recipientCount;bool anyActive;
        lock(gate)
        {
            if(!groups.TryGetValue(id,out group)||!group.Members.Contains(member)||item.SenderId==member)return;
            var key=(id,item.Id);
            if(!receipts.TryGetValue(key,out var map)){
                if(receipts.Count>1000) foreach(var old in receipts.Keys.Where(k=>!groups.ContainsKey(k.Group)||groups[k.Group].Store.Find(k.Item)==null).ToArray())receipts.Remove(old);
                map=new();receipts[key]=map;
            }
            if(map.TryGetValue(member,out var prior)&&prior.Verified)return;
            map[member]=new(Math.Clamp(bytes,0,item.Size),active,verified);
            var targets=group.Members.Where(m=>m!=item.SenderId).ToArray();
            recipientCount=targets.Length;confirmed=targets.Count(m=>map.GetValueOrDefault(m)?.Verified==true);
            anyActive=targets.Any(m=>map.GetValueOrDefault(m)?.Active==true);
            total=item.Size*recipientCount;
            completedBytes=targets.Sum(m=>map.GetValueOrDefault(m)?.Bytes??0);
        }
        group.Store.Report(item.Id,$"群文件 · {confirmed}/{recipientCount} 人已校验",completedBytes,total,anyActive);
    }
    public void Remove(string id)
    {
        string[] members;
        lock(gate)
        {
            if(!groups.TryGetValue(id,out var group))return;
            var file=Path.Combine(root,"groups.json");
            File.WriteAllText(file+".tmp",JsonSerializer.Serialize(groups.Values.Where(g=>g.Id!=id).Select(g=>new Definition(g.Id,g.Name,g.Members))));
            File.Move(file+".tmp",file,true);
            groups.Remove(id); members=group.Members;
            foreach(var key in receipts.Keys.Where(k=>k.Group==id).ToArray())receipts.Remove(key);
            // Preserve files/history on disk, but remove every remote access route.
        }
        Notify(members);Changed?.Invoke();
    }
}
