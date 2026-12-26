using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal static partial class LiveHub
{
    /// FLV tag 的时间戳（毫秒）。布局：tag 头第 4~6 字节是低 24 位、第 7 字节是高 8 位
    /// （大端在前、扩展字节在后）。不是 11 字节的 tag 头就返回 -1。
    private static int FlvTagTimestamp(byte[] tag)
    {
        if (tag == null || tag.Length < 11) return -1;
        return (tag[7] << 24) | (tag[4] << 16) | (tag[5] << 8) | tag[6];
    }

    private static bool FlvTagIsCodecHeader(byte[] tag)
    {
        if (tag == null || tag.Length < 17) return false;
        int payload = (tag[1] << 16) | (tag[2] << 8) | tag[3];
        return (tag[0] == 8 && payload >= 2 && (tag[11] >> 4) == 10 && tag[12] == 0)
            || (tag[0] == 9 && ((payload >= 2 && ((tag[11] & 15) == 7 || (tag[11] & 15) == 12) && tag[12] == 0)
                || (payload >= 5 && (tag[11] & 0x80) != 0 && (tag[11] & 15) == 0)));
    }

    /// 原地改写 FLV tag 的时间戳（低 24 位 + 扩展字节）。只动这 4 个字节，
    /// 所以 `PreviousTagSize` 仍然有效，不用重算。
    private static void SetFlvTagTimestamp(byte[] tag, long timestamp)
    {
        if (tag == null || tag.Length < 11) return;
        tag[4] = (byte)((timestamp >> 16) & 0xFF);
        tag[5] = (byte)((timestamp >> 8) & 0xFF);
        tag[6] = (byte)(timestamp & 0xFF);
        tag[7] = (byte)((timestamp >> 24) & 0xFF);
    }

    private static byte[] ReadCompleteFlvTag(Stream input, byte[] header)
    {
        try
        {
            if (header == null)
            {
                header = new byte[11];
                if (!ReadExactly(input, header, header.Length)) return null;
            }
            if (header.Length != 11 || (header[0] != 8 && header[0] != 9 && header[0] != 18)) return null;
            int payloadSize = (header[1] << 16) | (header[2] << 8) | header[3];
            if (payloadSize > 8 * 1024 * 1024) return null;
            byte[] tag = new byte[11 + payloadSize + 4];
            Buffer.BlockCopy(header, 0, tag, 0, 11);
            if (!ReadExactly(input, tag, 11, payloadSize + 4)) return null;
            int at = 11 + payloadSize;
            int previousSize = (tag[at] << 24) | (tag[at + 1] << 16) | (tag[at + 2] << 8) | tag[at + 3];
            return previousSize == payloadSize + 11 ? tag : null;
        }
        catch (Exception) { return null; }
    }

    private static bool ReadExactly(Stream input, byte[] buffer, int offset, int count)
    {
        while (count > 0)
        {
            int read = input.Read(buffer, offset, count);
            if (read <= 0) return false;
            offset += read;
            count -= read;
        }
        return true;
    }

    // 首连和重连必须按相同的 DataOffset 定位首个 tag。扩展字段完整转发，
    // 只有在 PreviousTagSize0 也读完并通过校验后才交给播放器。
    private static byte[] ReadRelayFlvHeader(Stream input)
    {
        byte[] header = new byte[9];
        if (!ReadExactly(input, header, header.Length)
            || header[0] != 'F' || header[1] != 'L' || header[2] != 'V'
            || header[3] != 1 || (header[4] & ~5) != 0) return null;
        int offset = (header[5] << 24) | (header[6] << 16) | (header[7] << 8) | header[8];
        if (offset < 9 || offset > 4096) return null;
        Array.Resize(ref header, offset + 4);
        if (!ReadExactly(input, header, 9, header.Length - 9)) return null;
        for (int i = offset; i < header.Length; i++)
            if (header[i] != 0) return null;
        return header;
    }

    // 重连时只丢弃 FLV 文件头与可选的首个 script tag。若读取不完整则重试上游，
    // 不把残缺 tag 接入已在播放的流。
    private static bool TrySkipFlvPreamble(Stream input, out byte[] firstTagHeader)
    {
        byte flags;
        return TrySkipFlvPreambleWithFlags(input, out firstTagHeader, out flags);
    }

    private static bool TrySkipFlvPreambleWithFlags(Stream input, out byte[] firstTagHeader, out byte flags)
    {
        firstTagHeader = null;
        flags = 0;
        try
        {
            byte[] header = ReadRelayFlvHeader(input);
            if (header == null) return false;
            flags = header[4];
            for (int tagIndex = 0; tagIndex < 8; tagIndex++)
            {
                byte[] tagHeader = new byte[11];
                if (!ReadExactly(input, tagHeader, 11)) return false;
                if (tagHeader[0] == 8 || tagHeader[0] == 9)
                {
                    firstTagHeader = tagHeader;
                    return true;
                }
                if (tagHeader[0] != 18) return false;
                int size = (tagHeader[1] << 16) | (tagHeader[2] << 8) | tagHeader[3];
                if (size > 8 * 1024 * 1024) return false;
                byte[] skip = new byte[8192];
                int remaining = size;
                while (remaining > 0)
                {
                    int read = input.Read(skip, 0, Math.Min(skip.Length, remaining));
                    if (read <= 0) return false;
                    remaining -= read;
                }
                byte[] previousSize = new byte[4];
                if (!ReadExactly(input, previousSize, 4)) return false;
                int statedSize = (previousSize[0] << 24) | (previousSize[1] << 16)
                    | (previousSize[2] << 8) | previousSize[3];
                if (statedSize != size + 11) return false;
            }
            return false; // 防止异常流无限插入 script tag
        }
        catch (Exception) { return false; }
    }

    private static bool ReadExactly(Stream input, byte[] buffer, int count)
    {
        int offset = 0;
        while (offset < count)
        {
            int read = input.Read(buffer, offset, count - offset);
            if (read <= 0) return false;
            offset += read;
        }
        return true;
    }

}
