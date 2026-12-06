using System.Buffers;
using System.Text;

namespace DesktopClone;

/// <summary>
/// 主程序、RDP 宿主与分身内进程共用的行协议：制表符分隔字段，换行结束一条消息，自由文本用 Base64。
/// 消息清单见模块 README。
/// </summary>
public static class CloneProtocol
{
    public const string Version = "2";
    public const int MaxMessageBytes = 64 * 1024;
    public const string HostRole = "rdp-host";
    public const string WorkerRole = "child-session";

    public static string Encode(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    public static bool TryDecode(string value, out string text)
    {
        try
        {
            text = Encoding.UTF8.GetString(Convert.FromBase64String(value));
            return true;
        }
        catch (FormatException)
        {
            text = "";
            return false;
        }
    }

    public static string Decode(string value) => TryDecode(value, out var text) ? text : "无法解码远端消息";

    public static byte[] Serialize(params string[] parts)
    {
        if (parts.Length == 0 || parts.Any(part => part.AsSpan().IndexOfAny('\t', '\r', '\n') >= 0))
            throw new ArgumentException("桌面分身消息包含非法字段", nameof(parts));
        var payload = Encoding.UTF8.GetBytes(string.Join('\t', parts) + "\n");
        if (payload.Length > MaxMessageBytes) throw new ArgumentException("桌面分身消息超过长度上限", nameof(parts));
        return payload;
    }

    public static string[] Parse(ReadOnlySpan<byte> line)
    {
        if (line.Length > MaxMessageBytes) throw new InvalidDataException("桌面分身消息超过长度上限");
        var text = Encoding.UTF8.GetString(line).TrimEnd('\r', '\n');
        if (text.Length == 0) throw new InvalidDataException("桌面分身消息为空");
        return text.Split('\t');
    }
}

/// <summary>把字节流切成消息行。上限只约束尚未结束的那一行，同一次读到的后续消息不计入。</summary>
public sealed class CloneLineReader
{
    private readonly ArrayBufferWriter<byte> pending = new();

    /// <summary>追加读到的字节，对每条完整消息调用 <paramref name="onLine"/>；空行跳过。</summary>
    public void Append(ReadOnlySpan<byte> data, Action<string[]> onLine)
    {
        while (data.Length > 0)
        {
            var end = data.IndexOf((byte)'\n');
            var chunk = end < 0 ? data : data[..end];
            if (pending.WrittenCount + chunk.Length > CloneProtocol.MaxMessageBytes)
                throw new InvalidDataException("桌面分身消息超过长度上限");
            pending.Write(chunk);
            if (end < 0) return;
            if (pending.WrittenSpan.TrimEnd((byte)'\r').Length > 0) onLine(CloneProtocol.Parse(pending.WrittenSpan));
            pending.Clear();
            data = data[(end + 1)..];
        }
    }
}
