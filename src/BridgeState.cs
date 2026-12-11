using System;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CitiesIIAgentBridge
{
    // Non-transport state files: session snapshot, STOP latch and the
    // auto-control preference. The command transport is HTTP only.
    internal sealed class BridgeState
    {
        public const int Protocol = 1;
        public readonly string Root;
        public readonly string AutoControlFile;

        public BridgeState(string root)
        {
            Root = root;
            AutoControlFile = Path.Combine(root, "auto-control");
            Directory.CreateDirectory(root);
        }

        public bool StopRequested => File.Exists(Path.Combine(Root, "STOP"));

        public void Publish(string session, string citySession, JObject state)
        {
            state["protocol"] = Protocol;
            state["session"] = session;
            state["citySession"] = citySession;
            state["heartbeatUtc"] = DateTime.UtcNow.ToString("O");
            AtomicWrite(Path.Combine(Root, "session.json"), state);
        }

        public static void AtomicWrite(string path, JObject value)
        {
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, value.ToString(Formatting.Indented), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }
}
