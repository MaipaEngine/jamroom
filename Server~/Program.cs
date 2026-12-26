using System;
using System.Collections.Generic;
using System.Threading;

namespace Jamroom
{
    static class Program
    {
        static int Main(string[] args)
        {
            var data = "jamroom-data";
            var port = Invite.DefaultPort;
            var addresses = new List<string>();
            var reset = false;
            for (var i = 0; i < args.Length; i++)
            {
                var hasValue = i + 1 < args.Length;
                if (args[i] == "--data" && hasValue) data = args[++i];
                else if (args[i] == "--port" && hasValue && int.TryParse(args[i + 1], out port)) i++;
                else if (args[i] == "--address" && hasValue) addresses.Add(args[++i]);
                else if (args[i] == "--new-invite") reset = true;
                else
                {
                    Console.Error.WriteLine("Usage: jamroom-server [--data folder] [--port 47800] [--address public-ip-or-name]... [--new-invite]");
                    return 2;
                }
            }

            addresses.AddRange(Invite.LocalAddresses());
            if (addresses.Count == 0) addresses.Add("127.0.0.1");
            using (var host = new Host(data, m => Console.WriteLine(DateTime.Now.ToString("HH:mm:ss ") + m)))
            {
                if (reset) host.ResetSecret();
                host.Start(port);
                Console.WriteLine("Jamroom server on port " + host.Port + ". Press Ctrl+C to stop.");
                Console.WriteLine("Invite code (treat it like a password):");
                Console.WriteLine(host.CreateInvite(addresses));
                var quit = new ManualResetEvent(false);
                Console.CancelKeyPress += (_, e) => { e.Cancel = true; quit.Set(); };
                AppDomain.CurrentDomain.ProcessExit += (_, __) => host.Dispose();
                quit.WaitOne();
            }
            return 0;
        }
    }
}
