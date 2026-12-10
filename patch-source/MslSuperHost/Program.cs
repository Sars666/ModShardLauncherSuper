using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using MslWorkbench;

namespace MslSuperHost
{
    public static class Program
    {
        [DllImport("kernel32.dll")]
        private static extern bool AttachConsole(int dwProcessId);

        [STAThread]
        public static int Main(string[] args)
        {
            try
            {
                // 0. Ensure Application.ResourceAssembly points to ModShardLauncher.dll
                //    so relative StartupUri="Main.xaml" and /ModShardLauncher;component/app.xaml resolve cleanly.
                var mslAsm = typeof(ModShardLauncher.App).Assembly;
                try
                {
                    Application.ResourceAssembly = mslAsm;
                }
                catch (InvalidOperationException)
                {
                    // If WPF already latched _resourceAssembly to EntryAssembly before Main,
                    // update the backing field directly (before Application.Current is created).
                    var field = typeof(Application).GetField("_resourceAssembly", BindingFlags.NonPublic | BindingFlags.Static);
                    if (field != null)
                    {
                        field.SetValue(null, mslAsm);
                    }
                }
                return RunInternal(args);
            }
            catch (Exception ex)
            {
                try
                {
                    string dir = AppContext.BaseDirectory;
                    string logDir = Path.Combine(dir, "logs");
                    Directory.CreateDirectory(logDir);
                    File.WriteAllText(Path.Combine(logDir, "startup_crash.txt"), ex.ToString());
                }
                catch
                {
                }
                try
                {
                    MessageBox.Show(ex.ToString(), "MSL-Super Startup Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }
                catch
                {
                }
                return 1;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int RunInternal(string[] args)
        {
            // 1. Register single unified AssemblyResolve redirect (ZERO dual Assembly.Load!)
            MslECompat.EnsureAssemblyRedirect();

            // 2. Unify CWD to executable directory so Settings.json, logs/, Mods/, ModSources/, export/ never split.
            string launcherDir = WorkbenchConfig.GetLauncherDirectory();
            try
            {
                if (!string.IsNullOrEmpty(launcherDir) && Directory.Exists(launcherDir))
                {
                    Directory.SetCurrentDirectory(launcherDir);
                }
            }
            catch
            {
            }

            // 3. Headless CLI benchmark / validation mode
            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (args[i] == "--headless-bench" || args[i] == "--validate-only")
                    {
                        // Attach parent console when invoked from terminal (WinExe subsystem)
                        try { AttachConsole(-1); } catch { }
                        return HeadlessRunner.Run(args);
                    }
                }
            }

            // 4. Launch WPF host with visible crash guard so double-click never fails silently.
            try
            {
                var app = new ModShardLauncher.App();
                app.InitializeComponent();
                return app.Run();
            }
            catch (Exception ex)
            {
                try
                {
                    string logDir = Path.Combine(string.IsNullOrEmpty(launcherDir) ? Directory.GetCurrentDirectory() : launcherDir, "logs");
                    Directory.CreateDirectory(logDir);
                    File.WriteAllText(Path.Combine(logDir, "startup_crash.txt"), ex.ToString());
                }
                catch
                {
                }
                try
                {
                    MessageBox.Show(ex.ToString(), "MSL-Super Startup Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }
                catch
                {
                }
                return 1;
            }
        }
    }
}
