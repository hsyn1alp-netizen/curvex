// Curvex — modified from SolidPilot (c) Çağatay Bakan, AGPL-3.0. See NOTICE.md.
using System;
using System.Configuration;
using System.Threading;
using Microsoft.Owin.Hosting;
using CurvexExecution.Infrastructure;

namespace CurvexExecution
{
    class Program
    {
        // Signalled to stop the server. Lets the host stay alive WITHOUT depending on
        // Console.ReadLine() — so the exe can run headless (launched in the background)
        // and not exit immediately when stdin is not an interactive console.
        private static readonly ManualResetEventSlim _shutdown = new ManualResetEventSlim(false);

        // Curvex listens on its own port (default 5001) so it can run beside the original SolidPilot
        // (5000). Precedence: --port N  >  CURVEX_PORT env var  >  app.config appSettings "Port"  >  5001.
        internal static int ResolvePort(string[] args)
        {
            int port;
            for (int i = 0; args != null && i < args.Length - 1; i++)
                if (args[i] == "--port" && int.TryParse(args[i + 1], out port) && port > 0 && port < 65536) return port;
            if (int.TryParse(Environment.GetEnvironmentVariable("CURVEX_PORT"), out port) && port > 0 && port < 65536) return port;
            try
            {
                if (int.TryParse(ConfigurationManager.AppSettings["Port"], out port) && port > 0 && port < 65536) return port;
            }
            catch { }
            return 5001;
        }

        // SolidWorks COM requires an STA thread. We host OWIN from a dedicated STA thread.
        static void Main(string[] args)
        {
            // Graceful Ctrl+C when run interactively; headless runs stay up until the
            // process is killed.
            Console.CancelKeyPress += (s, e) => { e.Cancel = true; _shutdown.Set(); };

            Exception threadException = null;

            var staThread = new Thread(() =>
            {
                try
                {
                    string baseAddress = "http://localhost:" + ResolvePort(args) + "/";
                    using (WebApp.Start<Startup>(url: baseAddress))
                    {
                        Console.WriteLine("Curvex execution server running at " + baseAddress);
                        Console.WriteLine("Press Ctrl+C to stop.");
                        ExecLog.Write("server started at " + baseAddress);
                        _shutdown.Wait();
                        ExecLog.Write("server shutting down");
                    }
                }
                catch (Exception ex)
                {
                    threadException = ex;
                    ExecLog.Write("FATAL host error: " + ex);
                }
            });

            staThread.SetApartmentState(ApartmentState.STA);
            staThread.IsBackground = false;
            staThread.Name = "SolidWorksSTAHost";
            staThread.Start();
            staThread.Join();

            if (threadException != null)
            {
                Console.Error.WriteLine("Fatal error: " + threadException.Message);
                Environment.Exit(1);
            }
        }
    }
}
