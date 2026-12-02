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
            Settings settings = Settings.Load(Settings.FindConfigFile(baseDir), baseDir);
            Log.Init(Path.Combine(settings.DataDirectory, "logs"), console);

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
            _web.Start();
            _worker = new Thread(Run);
            _worker.IsBackground = true;
            _worker.Name = "collector";
            _worker.Start();
            _inventoryWorker = new Thread(RunInventory);
            _inventoryWorker.IsBackground = true;
            _inventoryWorker.Name = "inventory";
            _inventoryWorker.Start();
        }

        public void Stop()
        {
            _stop.Set();
            _collector.RequestStop();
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
