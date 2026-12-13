using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;

internal static partial class LiveHub
{
    private static byte[] Fixture(bool reset)
    {
        using (var data = new MemoryStream())
        {
            for (int i = 0; i < 4096; i++)
            {
                int size = i % 2 == 0 ? 256 : 4096;
                byte[] tag = new byte[size + 15];
                tag[0] = (byte)(8 + i % 2);
                tag[2] = (byte)(size >> 8);
                SetFlvTagTimestamp(tag, (reset ? i % 512 : i) / 2 * 20);
                tag[11] = (byte)(i % 2 == 0 ? 0xaf : 0x27);
                for (int j = 12; j < 11 + size; j++) tag[j] = 1;
                tag[size + 13] = (byte)(size >> 8);
                tag[size + 14] = 11;
                data.Write(tag, 0, tag.Length);
            }
            return data.ToArray();
        }
    }

    private static long ProcessBatch(byte[] data, bool reset)
    {
        long sum = 0;
        var last = new int[2];
        var clock = new RelayTimeline();
        using (var input = new MemoryStream(data, false))
        {
            for (int i = 0; i < 4096; i++)
            {
                if (reset && i > 0 && i % 512 == 0) clock.BeginReconnect();
                var tag = ReadCompleteFlvTag(input, null);
                if (tag == null || !clock.Accept(tag)) throw new InvalidDataException("tag");
                int ts = FlvTagTimestamp(tag);
                if (i >= 2 && ts <= last[i % 2]) throw new InvalidDataException("clock");
                last[i % 2] = ts;
                sum += ts;
            }
            if (input.Position != input.Length || clock.Corrections != (reset ? 7 : 0))
                throw new InvalidDataException("reconnect");
        }
        return sum;
    }

    static void Main()
    {
        var cases = new[] { Fixture(false), Fixture(true) };
        for (int round = 0; round < 36; round++)
        for (int j = 0; j < 2; j++)
        {
            int index = (round + j) % 2;
            var timer = Stopwatch.StartNew();
            long check = 0;
            for (int loop = 0; loop < 16; loop++) check += ProcessBatch(cases[index], index == 1);
            timer.Stop();
            if (round >= 5) Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "{0},{1},{2:F6},{3}", round - 4, index == 1 ? "reconnect" : "steady",
                timer.Elapsed.TotalMilliseconds, check));
        }
    }
}
