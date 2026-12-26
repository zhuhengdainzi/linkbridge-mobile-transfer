using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Security.Principal;

namespace LinkBridge.Windows;

/// <summary>Current-user-only Explorer Send To inbox; never sends without the chat's confirmation.</summary>
internal static class ExplorerShare
{
    private static string PipeName => "LinkBridge.Share." + WindowsIdentity.GetCurrent().User!.Value;
    private static string Shortcut => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SendTo), "LinkBridge.lnk");
    public static string[] Files(IEnumerable<string> paths) => paths.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToArray();

    public static void Enable()
    {
        string executable=Environment.ProcessPath ?? throw new InvalidOperationException("无法确定程序位置");
        Type type=Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("系统不支持快捷方式");
        dynamic shell=Activator.CreateInstance(type)!;
        dynamic link=shell.CreateShortcut(Shortcut);
        link.TargetPath=executable;
        link.Description="发送文件到 LinkBridge";
        link.WorkingDirectory=Path.GetDirectoryName(executable);
        link.IconLocation=executable+",0";
        link.Save();
    }
    public static void RefreshShortcut() { try { if(File.Exists(Shortcut)) Enable(); } catch {} }

    public static async Task<bool> Forward(string[] files)
    {
        try {
            using var pipe=new NamedPipeClientStream(".",PipeName,PipeDirection.Out,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await pipe.ConnectAsync(timeout.Token);
            byte[] data=JsonSerializer.SerializeToUtf8Bytes(files);
            if(data.Length>65536)return false;
            await pipe.WriteAsync(data,timeout.Token);
            await pipe.FlushAsync(timeout.Token);
            return true;
        }catch{return false;}
    }
    public static async Task Listen(Func<string[],Task> receive,CancellationToken token)
    {
        while(!token.IsCancellationRequested)
        {
            try {
                using var pipe=new NamedPipeServerStream(PipeName,PipeDirection.In,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(token);
                using var time=CancellationTokenSource.CreateLinkedTokenSource(token);
                time.CancelAfter(TimeSpan.FromSeconds(10));
                using var bytes=new MemoryStream();
                byte[] buffer=new byte[4096];int count;
                while((count=await pipe.ReadAsync(buffer,time.Token))>0){ if(bytes.Length+count>65536)throw new InvalidDataException();bytes.Write(buffer,0,count); }
                var paths=Files(JsonSerializer.Deserialize<string[]>(bytes.ToArray())??[]);
                if(paths.Length>0)await receive(paths);
            }
            catch(OperationCanceledException)when(token.IsCancellationRequested){break;}
            catch { if(!token.IsCancellationRequested)try{await Task.Delay(300,token);}catch{} }
        }
    }
}
