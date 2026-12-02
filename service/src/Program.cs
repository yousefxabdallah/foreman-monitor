// Print Monitor - entry point.
//   (no arguments, started by Windows)  run as the "PrintMonitor" service
//   -console                            run in a console window for troubleshooting (elevated)
//   -setup [options] / -remove          machine configuration, run by the MSI (see Setup.cs)
using System;
using System.Collections.Generic;
using System.IO;
using System.ServiceProcess;
using System.Threading;

namespace PrintMonitor
{
    internal static class Program
    {
        public const string ServiceName = "PrintMonitor";

        private static int Main(string[] args)
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            Dictionary<string, string> options = Setup.ParseOptions(args);
            if (options.ContainsKey("setup") || options.ContainsKey("remove"))
            {
                try
                {
                    return options.ContainsKey("setup") ? Setup.Install(options, baseDir) : Setup.Remove();
                }
                catch (Exception ex)
                {
                    Log.Error("Setup failed", ex);
                    return 1;
                }
            }

            bool console = Environment.UserInteractive || options.ContainsKey("console");
            Settings settings = Settings.Load(Settings.ConfigFile, baseDir);
            Log.Init(Path.Combine(settings.DataDirectory, "logs"), console, true);

            MonitorHost host;
            try
            {
                host = new MonitorHost(settings);
            }
            catch (Exception ex)
            {
                Log.Error("Print Monitor could not initialise (data directory " + settings.DataDirectory + ")", ex);
                return 1;
            }

            if (!console)
            {
                ServiceBase.Run(new PrintMonitorService(host));
                return 0;
            }

            try
            {
                host.Start();
            }
            catch (Exception ex)
            {
                Log.Error("Print Monitor could not start", ex);
                return 1;
            }
            Console.WriteLine("Print Monitor is running in console mode. Press Enter to stop.");
            Console.ReadLine();
            host.Stop();
            return 0;
        }
    }

    internal sealed class PrintMonitorService : ServiceBase
    {
        private readonly MonitorHost _host;

        public PrintMonitorService(MonitorHost host)
        {
            _host = host;
            ServiceName = Program.ServiceName;
            CanStop = true;
            CanShutdown = true;
            AutoLog = true;
        }

        protected override void OnStart(string[] args)
        {
            _host.Start();
        }

        protected override void OnStop()
        {
            _host.Stop();
        }

        protected override void OnShutdown()
        {
            _host.Stop();
        }
    }

    internal sealed class MonitorHost
    {
        private readonly Settings _settings;
        private readonly JobStore _store;
        private readonly Inventory _inventory;
        private readonly Collector _collector;
        private readonly WebServer _web;
        private readonly ManualResetEvent _stop = new ManualResetEvent(false);
        private Thread _worker;
        private Thread _inventoryWorker;
        private Thread _webWorker;

        public MonitorHost(Settings settings)
        {
            _settings = settings;
            Directory.CreateDirectory(settings.DataDirectory);
            _store = new JobStore(settings.DataDirectory, settings.MultiplyPagesByCopies);
            _inventory = new Inventory(settings);
            _collector = new Collector(settings, _store);
            Reports reports = new Reports(settings, _store, _inventory, _collector);
            _web = new WebServer(settings, reports);
        }

        public void Start()
        {
            Log.Info("Print Monitor " + Reports.Version + " starting; monitoring " + _settings.ServerDisplayName + ".");
            // Collection comes first and never depends on the dashboard: a busy port or a missing
            // HTTPS certificate must not stop print jobs from being recorded.
            _worker = StartThread(Run, "collector");
            _inventoryWorker = StartThread(RunInventory, "inventory");
            _webWorker = StartThread(RunWeb, "web-start");
        }

        private static Thread StartThread(ThreadStart body, string name)
        {
            Thread t = new Thread(body);
            t.IsBackground = true;
            t.Name = name;
            t.Start();
            return t;
        }

        public void Stop()
        {
            _stop.Set();
            _collector.RequestStop();
            // Let a dashboard start that is in progress finish, so it cannot open the port after Stop.
            if (_webWorker != null) _webWorker.Join(TimeSpan.FromSeconds(10));
            _web.Stop();
            if (_worker != null && !_worker.Join(TimeSpan.FromSeconds(20)))
                Log.Warn("Collector did not stop within 20 seconds.");
            if (_inventoryWorker != null) _inventoryWorker.Join(TimeSpan.FromSeconds(5));
            Log.Info("Print Monitor stopped.");
        }

        private void Run()
        {
            try
            {
                _store.Load(_settings.RetentionDays);
            }
            catch (Exception ex)
            {
                Log.Error("Could not load stored print jobs", ex);
            }
            _collector.Initialize();

            DateTime nextRetention = DateTime.UtcNow.AddMinutes(10);
            do
            {
                try
                {
                    _collector.Poll();

                    if (DateTime.UtcNow >= nextRetention)
                    {
                        _store.ApplyRetention(_settings.RetentionDays);
                        nextRetention = DateTime.UtcNow.AddHours(6);
                    }
                }
                catch (Exception ex)
                {
                    Log.Error("Collector cycle failed", ex);
                }
            }
            while (!_stop.WaitOne(TimeSpan.FromSeconds(_settings.PollSeconds)));
        }

        // Starts the dashboard, retrying every minute if it fails (port in use, HTTPS certificate not
        // bound yet). The first failure is logged in full; recovery is logged too.
        private void RunWeb()
        {
            bool failed = false;
            do
            {
                try
                {
                    _web.Start();
                    if (failed) Log.Info("The dashboard started after earlier failures: " + _settings.DashboardUrl(), EventIds.DashboardStarted);
                    return;
                }
                catch (Exception ex)
                {
                    if (!failed)
                        Log.Error("The dashboard could not start. Print jobs are still being recorded; retrying every minute", ex, EventIds.DashboardFailed);
                    failed = true;
                }
            }
            while (!_stop.WaitOne(TimeSpan.FromMinutes(1)));
        }

        // Printer list and status (WMI) on its own thread, so a slow spooler never delays job collection.
        private void RunInventory()
        {
            do
            {
                try
                {
                    _inventory.Refresh();
                }
                catch (Exception ex)
                {
                    Log.Error("Printer list refresh failed", ex);
                }
            }
            while (!_stop.WaitOne(TimeSpan.FromMinutes(_settings.InventoryMinutes)));
        }
    }
}
