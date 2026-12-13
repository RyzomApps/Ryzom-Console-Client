using API.Plugins;

namespace McpBridge
{
    /// <summary>
    /// MCP bridge plugin for the RCC: exposes the client as one control endpoint
    /// (protocol v4) that an unmodified nel_mcp serves like a graphic Ryzom client.
    /// The method set lives in MethodSet, the state tracking in Listener.
    /// </summary>
    // ReSharper disable once UnusedMember.Global
    public class Main : Plugin
    {
        internal Listener Listener;

        public override void OnEnable()
        {
            Listener = new Listener(this);
            SaveDefaultConfig();
            ReloadConfig();
            GetClient().GetPluginManager().RegisterListeners(Listener, this, true);
        }

        public override void OnDisable()
        {
            Listener?.Shutdown();
            Listener = null;
        }
    }
}
