using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Windows.Forms;
using SocialDistance;

// Test-only ACT surface. No application instance, game process or saved config.
namespace Advanced_Combat_Tracker
{
    internal static class ActGlobals
    {
        internal static readonly MainForm oFormActMain = new MainForm();
        internal sealed class MainForm
        {
            public readonly Entry[] ActPlugins = { new Entry() };
        }
        internal sealed class Entry
        {
            public readonly FFXIV_ACT_Plugin.FFXIV_ACT_Plugin pluginObj = new FFXIV_ACT_Plugin.FFXIV_ACT_Plugin();
        }
    }
}

namespace FFXIV_ACT_Plugin
{
    internal sealed class FFXIV_ACT_Plugin
    {
        public PlayerPipelineTests.Repository DataRepository { get; set; }
    }
}

internal static class PlayerPipelineTests
{
    internal sealed class Actor
    {
        public uint ID { get; set; }
        public byte type { get; set; } = 1;
        public byte Job { get; set; } = 19;
        public string Name { get; set; }
        public float PosX { get; set; }
        public float PosY { get; set; }
        public float PosZ { get; set; }
    }

    private enum AlternateJob : byte { Scholar = 28 }
    private sealed class AlternateActor
    {
        public long ID => 3;
        public int type => 1;
        public AlternateJob Job => AlternateJob.Scholar;
        public string Name => "Alternate";
        public double PosX => 3d;
        public double PosY => 4d;
        public double PosZ => 0d;
    }

    internal sealed class Repository
    {
        public uint Self = 1;
        public IEnumerable Items;
        public int Calls;
        public uint GetCurrentPlayerID() => Self;
        public IEnumerable GetCombatantList() { Calls++; return Items; }
    }

    private static FfxivDataSource Connect(Repository repo)
    {
        Advanced_Combat_Tracker.ActGlobals.oFormActMain.ActPlugins[0].pluginObj.DataRepository = repo;
        var source = new FfxivDataSource();
        Require(source.TryConnect(), source.LastError);
        return source;
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static Actor[] Scene(int count)
    {
        var random = new Random(12345);
        var scene = new Actor[count + 1];
        for (int i = 0; i < count; i++)
            scene[i] = new Actor { ID = (uint)i + 2, Name = "Test " + i, Job = (byte)(19 + i % 15),
                type = (byte)(i % 4 == 3 ? 2 : 1), PosX = random.Next(-80, 81),
                PosY = random.Next(-80, 81), PosZ = random.Next(-10, 11) };
        scene[count] = new Actor { ID = 1, Name = "Me" };
        return scene;
    }

    private static float Distance(Actor a, Actor b)
    {
        float x = a.PosX - b.PosX, y = a.PosY - b.PosY, z = a.PosZ - b.PosZ;
        return (float)Math.Sqrt(x * x + y * y + z * z);
    }

    public static void Run()
    {
        var repo = new Repository();
        var source = Connect(repo);
        var scene = Scene(256);
        scene[0].Name = " ";
        scene[1] = null;
        scene[2].PosX = float.NaN;
        scene[4].PosX = float.PositiveInfinity;
        for (int i = 6; i < 12; i++)
            scene[i] = new Actor { ID = (uint)(i + 2), Name = i == 9 ? "A" : "a", PosX = 3, PosZ = 4 };
        repo.Items = scene;
        var self = scene.Last();
        foreach (int rows in new[] { 0, 1, 2, 12, 30, 300 })
        foreach (int range in new[] { 4, 5, 80, int.MaxValue })
        {
            var expected = scene.Where(a => a != null && a.ID != 1 && a.type == 1 &&
                    !string.IsNullOrWhiteSpace(a.Name) && Distance(self, a) <= range)
                .OrderBy(a => Distance(self, a)).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .Take(rows).ToArray();
            var actual = source.ReadPlayers(rows, range);
            Require(actual.Count == expected.Length, "result count: " + source.LastError);
            for (int i = 0; i < expected.Length; i++)
            {
                var a = actual[i];
                var b = expected[i];
                Require(a.Id == b.ID && a.Name == b.Name && a.JobId == b.Job &&
                        a.Distance == Distance(self, b) && a.LinkDistance == Distance(i == 0 ? self : expected[i - 1], b),
                        "ordering, exact 3D distance and DIFF");
            }
        }
        repo.Self = 999;
        Require(source.ReadPlayers(12, 100).Count == 0, "missing self");
        repo.Self = 1;
        repo.Items = Scene(8).Select(a => a);
        Require(source.ReadPlayers(12, 200).Count == 6, "non-indexed collection");
        repo.Items = new object[] { self, new AlternateActor() };
        var prior = source.ReadPlayers(1, 5);
        Require(prior.Count == 1 && prior[0].JobId == 28 && prior[0].Distance == 5, "converted property types");
        repo.Items = Scene(8);
        int calls = repo.Calls;
        source.ReadPlayers(1, 200);
        Require(repo.Calls == calls + 1 && prior[0].Name == "Alternate", "single fetch and prior snapshot isolation");

        using (var form = new OverlayForm { MaximumRows = 1, DistanceUnit = "m" })
        {
            var handle = form.Handle;
            int invalidations = 0;
            form.Invalidated += (s, e) => invalidations++;
            form.SetPlayers(Pair(5.001f, 6));
            Require(!form.HasActiveAlert, "above threshold");
            form.SetPlayers(Pair(4.999f, 6));
            Require(form.HasActiveAlert && invalidations >= 2, "threshold crossing inside same displayed tenth");
            form.SetPlayers(Pair(5, 5));
            Require(!form.HasActiveAlert, "strict threshold");
            form.DistanceUnit = "y";
            Require(form.HasActiveAlert == false, "yard conversion");
            form.SetPlayers(Pair(4.7f, 6));
            Require(!form.HasActiveAlert, "yards vs meters");
            form.EnableSpacingAlert = true;
            form.MaximumDistance = 1;
            form.SetPlayers(Pair(10, 9.999f));
            Require(form.HasActiveAlert, "DIFF outside display, hidden column and one row");
            form.SetPlayers(Pair(10, 10));
            Require(!form.HasActiveAlert, "equal DIFF");
            form.SetPlayers(null);
            Require(!form.HasActiveAlert && form.Handle == handle, "empty scene");
            form.SetPlayers(null);
            TestDirtyRegion(form);
        }
        Console.WriteLine("PASS player order, toME, DIFF, alert thresholds and hidden rows");
    }

    private static void TestDirtyRegion(OverlayForm form)
    {
        form.DistanceUnit = "m";
        form.MaximumRows = 12;
        form.MaximumDistance = 100;
        form.ShowLinkDistanceColumn = false;
        form.SetPlayers(Pair(5.001f, 6));
        Rectangle dirty = Rectangle.Empty;
        form.Invalidated += (s, e) => dirty = e.InvalidRect;
        form.SetPlayers(Pair(5.001f, 7));
        Require(dirty.IsEmpty, "unchanged visible rows should not repaint");
        form.ShowLinkDistanceColumn = true;
        using (var partial = new Bitmap(form.Width, form.Height))
        using (var full = new Bitmap(form.Width, form.Height))
        {
            Paint(form, partial, form.ClientRectangle);
            dirty = Rectangle.Empty;
            var next = Pair(5.001f, 7);
            next[0].Distance = next[0].LinkDistance = 4.999f;
            form.SetPlayers(next);
            Require(form.HasActiveAlert && !dirty.IsEmpty && dirty.Height < form.Height, "single row invalidation");
            Paint(form, partial, dirty);
            Paint(form, full, form.ClientRectangle);
            Require(Digest(partial) == Digest(full), "partial repaint matches full frame");
            dirty = Rectangle.Empty;
            form.SetPlayers(Pair(10, 9));
            Require(dirty == form.ClientRectangle && form.HasActiveAlert, "spacing alert updates header");
            form.AnonymousMode = true;
            dirty = Rectangle.Empty;
            var renamed = Pair(10, 9);
            renamed[0].Name = "New name";
            form.SetPlayers(renamed);
            Require(dirty.IsEmpty, "anonymous name change");
            renamed = Pair(10, 9);
            renamed[1].JobId = 20;
            form.SetPlayers(renamed);
            Require(!dirty.IsEmpty, "job change");
        }
    }

    private static void Paint(OverlayForm form, Bitmap bitmap, Rectangle clip)
    {
        using (var graphics = Graphics.FromImage(bitmap))
        using (var args = new PaintEventArgs(graphics, clip))
        using (var brush = new SolidBrush(form.BackColor))
        {
            graphics.SetClip(clip);
            graphics.FillRectangle(brush, clip);
            typeof(OverlayForm).GetMethod("OnPaint",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .Invoke(form, new object[] { args });
        }
    }

    private static string Digest(Bitmap bitmap)
    {
        using (var stream = new MemoryStream())
        using (var sha = SHA256.Create())
        {
            bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
            return BitConverter.ToString(sha.ComputeHash(stream.ToArray()));
        }
    }

    private static PlayerDistance[] Pair(float distance, float link) => new[] {
        new PlayerDistance { Id = 2, JobId = 19, Distance = distance, LinkDistance = distance, Name = "A" },
        new PlayerDistance { Id = 3, JobId = 24, Distance = distance + 1, LinkDistance = link, Name = "B" }
    };

    private static void Measure(string label, int n, Action<int> action)
    {
        for (int i = 0; i < 40; i++) action(i);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        using (var process = Process.GetCurrentProcess())
        {
            var timer = new Stopwatch();
            var cpu = process.TotalProcessorTime;
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            timer.Start();
            for (int i = 0; i < n; i++) action(i);
            timer.Stop();
            bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
            Console.WriteLine("{0} n={1} wall={2:F2}us/op CPU={3:F1}ms total allocated={4:F0}B/op",
                label, n, timer.Elapsed.TotalMilliseconds * 1000 / n,
                (process.TotalProcessorTime - cpu).TotalMilliseconds, bytes / (double)n);
        }
    }

    public static void Benchmark()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var repo = new Repository();
        var source = Connect(repo);
        foreach (int size in new[] { 8, 256 })
        {
            repo.Items = Scene(size);
            Measure("Read " + size, size == 8 ? 30000 : 2000, i => {
                Require(source.ReadPlayers(12, int.MaxValue).Count == Math.Min(12, size * 3 / 4), "read");
            });
        }
        var rows = source.ReadPlayers(12, int.MaxValue);
        using (var form = new OverlayForm { ShowLinkDistanceColumn = true, EnableSpacingAlert = true })
        using (var bitmap = new Bitmap(form.Width, form.Height))
        {
            var handle = form.Handle;
            int requests = 0;
            form.Invalidated += (s, e) => requests++;
            form.SetPlayers(rows);
            Measure("Alert", 250000, i => { var alert = form.HasActiveAlert; });
            foreach (bool moving in new[] { false, true })
            {
                int paints = 0;
                Measure(moving ? "Moving" : "Still", 200, i => {
                    if (i == 0) paints = 0;
                    requests = 0;
                    var snapshot = source.ReadPlayers(12, int.MaxValue);
                    if (moving) snapshot[0].Distance += (i % 2) * 0.25f;
                    form.SetPlayers(snapshot);
                    var alert = form.HasActiveAlert;
                    if (requests > 0)
                    {
                        form.DrawToBitmap(bitmap, form.ClientRectangle);
                        paints++;
                    }
                });
                Console.WriteLine("Paints requested: " + paints);
            }
            Paint(form, bitmap, form.ClientRectangle);
            Console.WriteLine("Frame: " + Digest(bitmap));
        }
    }
}
