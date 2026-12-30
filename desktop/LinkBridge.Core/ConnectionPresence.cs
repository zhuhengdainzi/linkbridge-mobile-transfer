namespace LinkBridge.Core;

public enum PhonePresence { Offline, Checking, Online }
public enum CloudMailboxAvailability { Disabled, NeedsFirstConnection, Checking, Available, Unavailable, CapacityFull }

/// <summary>Only notify transitions of the selected private conversation.
/// Checking is an honest temporary observation, not a confirmed disconnect.</summary>
public sealed class ConnectionNoticeTracker
{
    public static readonly TimeSpan DisplayDuration=TimeSpan.FromSeconds(5);
    private string? conversation;
    private PhonePresence? confirmed;
    public string? Observe(string? id,bool isGroup,PhonePresence presence)
    {
        if(id!=conversation||isGroup||id is null)
        {
            conversation=id;
            confirmed=isGroup||id is null||presence==PhonePresence.Checking?null:presence;
            return null;
        }
        if(presence==PhonePresence.Checking)return null;
        string? message=null;
        if(confirmed is not null&&confirmed!=presence)
            message=presence==PhonePresence.Online?"手机连接已恢复":"手机已离线";
        confirmed=presence;
        return message;
    }
}
