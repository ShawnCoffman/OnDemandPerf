using OnDemandPerf;
using OnDemandPerf.Core;

namespace OnDemandPerf.LayoutTests;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.SystemAware);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        using var form = new TestWindow(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing.exe")) { Opacity = 0, TopMost = false };
        form.Show();
        var sample = new AnalysisResult
        {
            DurationSeconds = 49.4,
            Device = new DeviceInfo("Workstation", "Windows", "x64", "Example processor", 16, ".NET 10")
            {
                InstalledMemory = new InstalledMemory
                {
                    Type = "DDR5", TotalBytes = 32UL << 30, ModuleCount = 2, ConfiguredMts = 5600, SlotCount = 4,
                    Modules = [new() { SizeBytes = 16UL << 30 }, new() { SizeBytes = 16UL << 30 }]
                },
                TestDrive = new DriveIdentity { Model = "Example SSD", Volume = @"C:\", BusType = "NVMe", IsSolidState = true }
            },
            Cpu = new CpuResult { SingleThread = new CpuMeasurement { MBps = 90.1 } },
            Memory = new MemoryResult { CopyGBps = 22.4, ReadGBps = 30.1, WriteGBps = 25.6, MultiThreadReadGBps = 58.3 },
            Disk = new DiskResult { Measurements = { new DiskMeasurement("RandomRead", "Success", 4096, 50000,
                204800000, 2, 102.4, 25000, .04, .08, true, "TimeBudget") } }
        };
        int failures = 0;
        foreach (var height in new[] { 590, 520, 440, 380, 590 })
        {
            var area = new Rectangle(0, 0, 1200, form.LogicalToDeviceUnits(height + 24));
            form.PlaceInArea(area);
            if (height == 590 && form.StatusText == "Ready to test") Render("ready");
            form.ShowResult(sample);
            Render($"result-{height}");
            if (!area.Contains(form.Bounds)) throw new Exception("Panel outside work area");
            var output = Descendants(form).OfType<TextBox>().Single();
            if (output.Height < output.Font.Height * 2) throw new Exception("Activity area too short");
            var actions = Descendants(form).OfType<Button>().Where(b => b.Text != "×").ToArray();
            if (actions.Length != 4) throw new Exception("Missing actions");
            foreach (var action in actions)
            {
                if (action.Parent!.ClientRectangle.Contains(action.Bounds) &&
                    TextRenderer.MeasureText(action.Text, action.Font).Width <= action.Width) continue;
                Console.Error.WriteLine($"Clipped at {height}: {action.Text} {action.Bounds} in {action.Parent.ClientSize}");
                failures++;
            }
        }
        form.RunAsync().GetAwaiter().GetResult(); // missing executable fails before any asynchronous work
        if (form.CanOpenResults || Descendants(form).OfType<Button>().Single(b => b.Text == "Copy Summary").Enabled ||
            form.StatusText != "Test could not finish") throw new Exception("Failed run offered stale results");
        if (failures != 0) throw new Exception($"{failures} clipped controls");
        Console.WriteLine($"PASS: tray panel at four heights ({form.DeviceDpi} DPI).");

        void Render(string name)
        {
            if (args.Length == 0) return;
            Directory.CreateDirectory(args[0]);
            using var bitmap = new Bitmap(form.Width, form.Height);
            form.DrawToBitmap(bitmap, form.ClientRectangle);
            bitmap.Save(Path.Combine(args[0], name + ".png"));
        }
    }

    private static IEnumerable<Control> Descendants(Control parent) =>
        parent.Controls.Cast<Control>().SelectMany(child => Descendants(child).Prepend(child));
}
