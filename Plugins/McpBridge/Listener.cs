using System;
using System.Text.Json.Nodes;
using API.Chat;
using API.Client;
using API.Plugins;

namespace McpBridge
{
    /// <summary>
    /// Owns the endpoint. Lifecycle: start on OnInitialize, state from the impulses,
    /// Update from OnUpdate, stop on OnDisable.
    /// </summary>
    internal class Listener : ListenerBase
    {
        private readonly Main _plugin;
        private CtrlEndpoint _endpoint;
        private MethodSet _methods;

        public Listener(Main plugin)
        {
            _plugin = plugin;
        }

        public override void OnInitialize()
        {
            var listenName = _plugin.GetConfig().GetString("listenName", "rcc");
            var trusted = _plugin.GetConfig().GetString("trusted", "false").Equals("true", StringComparison.OrdinalIgnoreCase);
            var contentSource = _plugin.GetConfig().GetString("contentSource", "");

            _endpoint = new CtrlEndpoint(listenName);
            _endpoint.SetTrusted(trusted, contentSource);
            _methods = new MethodSet(_plugin);
            _methods.Register(_endpoint);
            if (!_endpoint.Start(out var error))
            {
                _plugin.GetLogger().Error($"MCP endpoint '{listenName}' did not start: {error}");
                _endpoint = null;
                return;
            }
            _plugin.GetLogger().Info($"MCP endpoint '{listenName}' listening ({(_endpoint.Trusted ? "trusted" : "untrusted")}).");
        }

        public override void OnUpdate()
        {
            _endpoint?.Update(allowControl: true);
            TrackState();
        }

        public override void OnGameJoined()
        {
            _endpoint?.SetState("in_game", "joined");
            _endpoint?.AddEvent("state", new JsonObject { ["state"] = "in_game" });
        }

        public override bool OnDisconnect(DisconnectReason reason, string message)
        {
            _endpoint?.SetState("offline", reason.ToString());
            _endpoint?.AddEvent("state", new JsonObject
            {
                ["state"] = "offline",
                ["reason"] = reason.ToString(),
                ["message"] = message ?? string.Empty
            });
            return base.OnDisconnect(reason, message);
        }

        public override void OnInternalCommand(string commandName, string commandParams, string result)
        {
            _endpoint?.AddEvent("internal_command", new JsonObject
            {
                ["command"] = commandName ?? string.Empty,
                ["params"] = commandParams ?? string.Empty,
                ["result"] = result != null && result.Length > 4096 ? result.Substring(0, 4096) : result
            });
        }

        public override void OnDatabaseUpdatePlayer(uint serverTick)
        {
            _endpoint?.AddEvent("db", new JsonObject { ["tick"] = serverTick });
        }

        /// The state a tool sees, and the attention it carries: computed every tick from the
        /// connection state and whether the character is in the game world. Probe and Stalled keep
        /// in_game and raise the attention "unstable".
        private void TrackState()
        {
            if (_endpoint == null)
                return;
            ApiConnectionState connection = _plugin.GetClient().GetConnectionState();
            bool inGame = _plugin.GetClient().IsInGame();
            string mapped = MapConnectionState(connection, inGame);
            string detail = connection.ToString();
            if (!string.Equals(_endpoint.State, mapped, StringComparison.Ordinal) ||
                !string.Equals(_endpoint.Detail, detail, StringComparison.Ordinal))
                _endpoint.SetState(mapped, detail);
            _endpoint.SetAttention(connection == ApiConnectionState.Probe || connection == ApiConnectionState.Stalled
                ? "unstable"
                : string.Empty);
        }

        /// The mapping of 10 API connection states to the 4 states
        /// of the endpoint, with Probe/Stalled staying in_game and marked unstable via attention.
        internal string MapConnectionState(ApiConnectionState connection, bool inGame)
        {
            switch (connection)
            {
                case ApiConnectionState.Quit:
                    return "quitting";
                case ApiConnectionState.Connected:
                    return inGame ? "in_game" : "connecting";
                case ApiConnectionState.Probe:
                case ApiConnectionState.Stalled:
                    return "in_game";
                case ApiConnectionState.Synchronize:
                case ApiConnectionState.Login:
                case ApiConnectionState.Authenticate:
                    return "connecting";
                default:
                    return "offline"; // NotInitialized, NotConnected, Disconnect
            }
        }

        public override void OnChat(uint compressedSenderIndex, string ucstr, string rawMessage,
            ChatGroupType mode, uint dynChatId, string senderName, uint bubbleTimer)
        {
            _endpoint?.AddEvent("chat", new JsonObject { ["from"] = senderName, ["text"] = rawMessage });
        }

        public override void OnTell(string ucstr, string senderName)
        {
            // The client passes the tell's raw text as ucstr (RyzomClient.cs:460).
            _endpoint?.AddEvent("tell", new JsonObject { ["from"] = senderName, ["text"] = ucstr ?? string.Empty });
        }

        public override void OnEntityCreate(byte slot)
        {
            _endpoint?.AddEvent("entity", new JsonObject { ["what"] = "create", ["slot"] = slot });
        }

        public override void OnEntityRemove(byte slot)
        {
            _endpoint?.AddEvent("entity", new JsonObject { ["what"] = "remove", ["slot"] = slot });
        }

        public override void OnUserBars(byte msgNumber, int hp, int sap, int sta, int focus)
        {
            _endpoint?.AddEvent("bars", new JsonObject { ["hp"] = hp, ["sap"] = sap, ["sta"] = sta, ["focus"] = focus });
        }

        public override void OnPluginLog(string pluginName, string level, string message)
        {
            _endpoint?.AddLog("[" + pluginName + "] " + message, level);
        }

        public void Shutdown()
        {
            _methods?.Shutdown();
            _endpoint?.Stop("plugin disabled");
            _endpoint?.Dispose();
            _endpoint = null;
        }
    }
}
