// AppMixer: Windows helper for Virtual Mixer.
// Lists every app audio session (playback and microphone), reports level and state,
// and sets each app's session volume on request.
// Protocol: one JSON object per line.
//   out -> {"apps":[{"key":"out|chrome","name":"Google Chrome","flow":"out","active":true,"peak":0.42}]}
//   in  <- {"cmd":"vol","key":"out|chrome","v":0.5} | {"cmd":"clear","key":"out|chrome"} | {"cmd":"quit"}
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

class Sess
{
    public AudioSessionControl S;
    public string Key;
    public string Name;
    public string Flow;
}

static class Program
{
    static readonly ConcurrentQueue<string> Queue = new ConcurrentQueue<string>();
    static readonly Dictionary<string, float> Want = new Dictionary<string, float>();
    static readonly Dictionary<uint, Tuple<string, string>> Names = new Dictionary<uint, Tuple<string, string>>();
    static volatile bool Quit;
    static string Self = "virtual mixer";

    static void Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        Console.InputEncoding = new UTF8Encoding(false);
        if (args.Length > 0 && args[0].Length > 0) Self = args[0].ToLowerInvariant();

        var reader = new Thread(() =>
        {
            try
            {
                string line;
                while ((line = Console.ReadLine()) != null) Queue.Enqueue(line);
            }
            catch { }
            Quit = true;
        });
        reader.IsBackground = true;
        reader.Start();

        var en = new MMDeviceEnumerator();
        var list = new List<Sess>();
        var devices = new List<MMDevice>();
        var lastRefresh = DateTime.MinValue;

        while (!Quit)
        {
            string cmd;
            while (Queue.TryDequeue(out cmd)) Handle(cmd, list);
            if (Quit) break;

            if ((DateTime.UtcNow - lastRefresh).TotalMilliseconds > 1000)
            {
                lastRefresh = DateTime.UtcNow;
                try { list = Refresh(en, devices); } catch { }
            }

            foreach (var s in list)
            {
                float g;
                if (!Want.TryGetValue(s.Key, out g)) continue;
                try
                {
                    var v = s.S.SimpleAudioVolume;
                    if (Math.Abs(v.Volume - g) > 0.001f) v.Volume = g;
                }
                catch { }
            }

            try { Emit(list); } catch { }
            Thread.Sleep(60);
        }

        // Give every app its normal volume back.
        foreach (var s in list)
        {
            if (!Want.ContainsKey(s.Key)) continue;
            try { s.S.SimpleAudioVolume.Volume = 1f; } catch { }
        }
    }

    static void Handle(string line, List<Sess> list)
    {
        try
        {
            using (var doc = JsonDocument.Parse(line))
            {
                var r = doc.RootElement;
                var c = r.GetProperty("cmd").GetString();
                if (c == "quit") { Quit = true; return; }
                var key = r.GetProperty("key").GetString();
                if (c == "vol")
                {
                    var v = (float)r.GetProperty("v").GetDouble();
                    Want[key] = Math.Max(0f, Math.Min(1f, v));
                }
                else if (c == "clear")
                {
                    if (Want.Remove(key))
                    {
                        foreach (var s in list)
                            if (s.Key == key) { try { s.S.SimpleAudioVolume.Volume = 1f; } catch { } }
                    }
                }
            }
        }
        catch { }
    }

    static Tuple<string, string> NameOf(uint pid)
    {
        Tuple<string, string> t;
        if (Names.TryGetValue(pid, out t)) return t;
        string proc = "pid" + pid, name = proc;
        try
        {
            var p = Process.GetProcessById((int)pid);
            proc = p.ProcessName;
            name = proc;
            try
            {
                var d = p.MainModule.FileVersionInfo.FileDescription;
                if (!string.IsNullOrWhiteSpace(d)) name = d.Trim();
            }
            catch
            {
                try { if (!string.IsNullOrWhiteSpace(p.MainWindowTitle)) name = p.MainWindowTitle; } catch { }
            }
        }
        catch { }
        if (name.Length > 40) name = name.Substring(0, 40);
        t = Tuple.Create(proc.ToLowerInvariant(), name);
        Names[pid] = t;
        return t;
    }

    static List<Sess> Refresh(MMDeviceEnumerator en, List<MMDevice> devices)
    {
        foreach (var d in devices) { try { d.Dispose(); } catch { } }
        devices.Clear();
        var list = new List<Sess>();
        foreach (var dev in en.EnumerateAudioEndPoints(DataFlow.All, DeviceState.Active))
        {
            devices.Add(dev);
            string flow;
            try { flow = dev.DataFlow == DataFlow.Capture ? "in" : "out"; } catch { continue; }
            AudioSessionManager mgr;
            try { mgr = dev.AudioSessionManager; mgr.RefreshSessions(); } catch { continue; }
            var sessions = mgr.Sessions;
            if (sessions == null) continue;
            for (int i = 0; i < sessions.Count; i++)
            {
                AudioSessionControl s;
                try { s = sessions[i]; } catch { continue; }
                string proc, name;
                try
                {
                    if (s.IsSystemSoundsSession)
                    {
                        if (flow == "in") continue;
                        proc = "_system"; name = "Системные звуки";
                    }
                    else
                    {
                        var t = NameOf(s.GetProcessID);
                        proc = t.Item1; name = t.Item2;
                    }
                }
                catch { continue; }
                if (proc == Self || proc == "audiodg") continue;
                list.Add(new Sess { S = s, Key = flow + "|" + proc, Name = name, Flow = flow });
            }
        }
        return list;
    }

    static void Emit(List<Sess> list)
    {
        var groups = new Dictionary<string, Tuple<Sess, bool, float>>();
        var order = new List<string>();
        foreach (var s in list)
        {
            bool active = false; float peak = 0f;
            try { active = s.S.State == AudioSessionState.AudioSessionStateActive; } catch { }
            try { peak = s.S.AudioMeterInformation.MasterPeakValue; } catch { }
            Tuple<Sess, bool, float> g;
            if (groups.TryGetValue(s.Key, out g))
                groups[s.Key] = Tuple.Create(g.Item1, g.Item2 || active, Math.Max(g.Item3, peak));
            else { groups[s.Key] = Tuple.Create(s, active, peak); order.Add(s.Key); }
        }
        var sb = new StringBuilder("{\"apps\":[");
        bool first = true;
        foreach (var k in order)
        {
            var g = groups[k];
            if (!first) sb.Append(',');
            first = false;
            sb.Append("{\"key\":").Append(JsonSerializer.Serialize(k))
              .Append(",\"name\":").Append(JsonSerializer.Serialize(g.Item1.Name))
              .Append(",\"flow\":\"").Append(g.Item1.Flow)
              .Append("\",\"active\":").Append(g.Item2 ? "true" : "false")
              .Append(",\"peak\":").Append(g.Item3.ToString("0.###", CultureInfo.InvariantCulture))
              .Append('}');
        }
        sb.Append("]}");
        Console.Out.WriteLine(sb.ToString());
        Console.Out.Flush();
    }
}
