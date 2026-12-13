using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using API;
using API.BotChat;
using API.Client;
using API.Commands;
using API.Database;
using API.Entity;
using API.Inventory;

namespace McpBridge
{
    /// <summary>
    /// The first real method set, an instance class owned by the Listener (no statics). Every
    /// method is a delegate over the client facade; it runs on the main thread inside
    /// CtrlEndpoint.Update, so all reads are main-thread reads as the API contracts ask.
    /// </summary>
    internal sealed class MethodSet
    {
        /// What one answer carries of a command response at most.
        private const int MaxResponseChars = 64 * 1024;

        private readonly Main _plugin;
        private readonly List<(string Path, IReadOnlyList<string> LeafNames)> _watchedPaths = new();
        private CtrlEndpoint _endpoint;
        private bool _mapDataWarned;

        public MethodSet(Main plugin)
        {
            _plugin = plugin;
        }

        private IClient Client => _plugin.GetClient();

        public void Register(CtrlEndpoint endpoint)
        {
            _endpoint = endpoint;
            endpoint.AddMethod(StateGet());
            endpoint.AddMethod(ChatSend());
            endpoint.AddMethod(CtrlRunCommand());
            endpoint.AddMethod(CtrlCommands());
            endpoint.AddMethod(EntityList());
            endpoint.AddMethod(EntityGet());
            endpoint.AddMethod(InventoryList());
            endpoint.AddMethod(DbGet());
            endpoint.AddMethod(DbWatch());
            endpoint.AddMethod(DbUnwatch());
            endpoint.AddMethod(DialogList());
            endpoint.AddMethod(DialogAnswer());
            endpoint.AddMethod(WorldTp());
            endpoint.AddMethod(WorldGoTo());
            endpoint.AddMethod(WorldStop());
            endpoint.AddMethod(MapView());
            endpoint.AddMethod(ClientQuit());
            endpoint.SetQuitMethod("client.quit");
        }

        /// Drops every database subscription (the plugin must not leave observers behind).
        public void Shutdown()
        {
            if (_watchedPaths.Count == 0)
                return;
            try
            {
                IDatabaseManager database = Client.GetApiDatabaseManager();
                foreach ((string path, IReadOnlyList<string> leafNames) in _watchedPaths)
                    database.Unsubscribe(path, leafNames);
            }
            catch (Exception)
            {
                // the client may already be tearing down; nothing else to do here
            }
            _watchedPaths.Clear();
        }

        private CtrlFunctionMethod StateGet()
        {
            return new CtrlFunctionMethod("state.get",
                "State of the client: the connection state mapped to offline/connecting/in_game/quitting, " +
                "plus what a session needs to know (in game, position push, chat queue). Answers run on the " +
                "client tick, so an answer can lag the call.",
                new CtrlSchema(), true,
                call =>
                {
                    IClient client = Client;
                    ApiConnectionState connection = client.GetConnectionState();
                    bool inGame = client.IsInGame();
                    TimeSpan throttle = client.GetChatThrottleRemaining();
                    call.Reply(new JsonObject
                    {
                        ["state"] = _plugin.Listener.MapConnectionState(connection, inGame),
                        ["connection"] = connection.ToString(),
                        ["in_game"] = inGame,
                        ["connected"] = client.IsConnected(),
                        ["position_push"] = client.IsPositionPushEnabled(),
                        ["chat_queue_depth"] = client.GetChatQueueDepth(),
                        ["chat_throttle_ms"] = (long)Math.Max(0, Math.Ceiling(throttle.TotalMilliseconds))
                    });
                });
        }

        private CtrlFunctionMethod ChatSend()
        {
            return new CtrlFunctionMethod("chat.send",
                "Send one line to the chat. The client chat queue sends one message per 2 s: while it is " +
                "busy the answer says {kind: \"busy\", retry_after_ms} instead of queueing silently.",
                new CtrlSchema().Str("text", "The line to send.", true), false,
                call =>
                {
                    string text = Str(call.Args, "text");
                    if (text.Trim().Length == 0)
                    {
                        call.Fail("text must not be empty");
                        return;
                    }
                    IClient client = Client;
                    int depth = client.GetChatQueueDepth();
                    TimeSpan throttle = client.GetChatThrottleRemaining();
                    if (depth > 0 || throttle > TimeSpan.Zero)
                    {
                        call.Reply(new JsonObject
                        {
                            ["kind"] = "busy",
                            ["sent"] = false,
                            ["retry_after_ms"] = (long)Math.Ceiling(throttle.TotalMilliseconds),
                            ["queue_depth"] = depth
                        });
                        return;
                    }
                    client.SendText(text);
                    call.Reply(new JsonObject { ["sent"] = true, ["queue_depth"] = client.GetChatQueueDepth() });
                });
        }

        /// ctrl.run_command, in the shape the C++ endpoint answers (runRunCommandMethod): the command
        /// name only, its arguments as a list that reach the command as given, and the answer with
        /// ok, output, output_lines, truncated and shown. Privileged, as a command can do anything.
        private CtrlFunctionMethod CtrlRunCommand()
        {
            return new CtrlFunctionMethod("ctrl.run_command",
                "Runs an internal RCC command by name (no slash, no arguments in the name), with the " +
                "arguments as a list that reach the command as given. The answer says ok and what the " +
                "command wrote (output, capped); async commands answer with an acknowledgement only, " +
                "their real result reaches the logger and the internal_command event.",
                new CtrlSchema()
                    .Str("command", "The name of the command only, e.g. 'itemdetail'.", true)
                    .Strings("args", "The arguments, one per entry; they are joined as given."),
                false,
                call =>
                {
                    string name = Str(call.Args, "command").Trim();
                    if (name.Length == 0)
                    {
                        call.Fail("command is required");
                        return;
                    }
                    if (name.IndexOfAny(new[] { ' ', '\t' }) >= 0)
                    {
                        call.Fail("command is the name of the command only; its arguments go in args");
                        return;
                    }
                    IClient client = Client;
                    string cmd = name.ToLowerInvariant();
                    if (!client.IsValidCommand(cmd))
                    {
                        call.Fail("unknown command '" + name + "'; ctrl.commands with contains '" + name + "' finds similar ones");
                        return;
                    }
                    string line = cmd;
                    if (call.Args["args"] is JsonArray args)
                        foreach (JsonNode arg in args)
                            line += " " + (arg is JsonValue value && value.TryGetValue(out string text) ? text : arg?.ToString() ?? string.Empty);
                    bool ran = client.PerformInternalCommand(line, out string response);
                    string text2 = Cap(response);
                    string[] lines = text2.Length > 0 ? text2.Split('\n') : Array.Empty<string>();
                    const int maxLines = 5000;
                    JsonArray output = new JsonArray();
                    for (int i = 0; i < lines.Length && i < maxLines; ++i)
                        output.Add(lines[i].TrimEnd('\r'));
                    JsonObject result = new JsonObject
                    {
                        ["command"] = cmd,
                        ["ok"] = ran,
                        ["output"] = output,
                        ["output_lines"] = lines.Length,
                        ["truncated"] = lines.Length > output.Count,
                        ["shown"] = new JsonArray()
                    };
                    if (client.IsCommandAsync(cmd))
                    {
                        result["async"] = true;
                        result["note"] = "async command: the real result reaches the logger and the internal_command event";
                    }
                    call.Reply(result);
                }) { Privileged = true };
        }

        /// ctrl.commands, in the shape the C++ endpoint answers (runCommandsMethod): entries with
        /// name, kind, args and help, plus total, truncated and a note when a filter would help.
        private CtrlFunctionMethod CtrlCommands()
        {
            return new CtrlFunctionMethod("ctrl.commands",
                "The catalogue of internal RCC commands: name, aliases, usage, description, category and " +
                "whether it is async. Filter with prefix (case sensitive, as the commands are) or contains " +
                "(case-insensitive); without either, only a few entries come and total says how many there are.",
                new CtrlSchema()
                    .Str("prefix", "Only names starting with this (case sensitive).")
                    .Str("contains", "Only commands whose name, usage or description contains this (case-insensitive).")
                    .Integer("limit", "At most this many entries (100 with a filter, 40 without)."),
                true,
                call =>
                {
                    string prefix = Str(call.Args, "prefix");
                    string contains = Str(call.Args, "contains");
                    bool filtered = prefix.Length > 0 || contains.Length > 0;
                    int limit = Int(call.Args, "limit", filtered ? 100 : 40, 1, 1000);
                    JsonArray list = new JsonArray();
                    int total = 0;
                    foreach (CommandInfo info in Client.GetCommandCatalogue())
                    {
                        if (prefix.Length > 0 && !info.Name.StartsWith(prefix, StringComparison.Ordinal))
                            continue;
                        if (contains.Length > 0
                            && info.Name.IndexOf(contains, StringComparison.OrdinalIgnoreCase) < 0
                            && (info.Usage ?? string.Empty).IndexOf(contains, StringComparison.OrdinalIgnoreCase) < 0
                            && (info.Description ?? string.Empty).IndexOf(contains, StringComparison.OrdinalIgnoreCase) < 0)
                            continue;
                        ++total;
                        if (list.Count >= limit)
                            continue;
                        JsonArray aliases = new JsonArray();
                        if (info.Aliases != null)
                            foreach (string alias in info.Aliases)
                                aliases.Add(alias);
                        list.Add(new JsonObject
                        {
                            ["name"] = info.Name,
                            ["kind"] = "command",
                            ["aliases"] = aliases,
                            ["args"] = info.Usage,
                            ["help"] = info.Description,
                            ["category"] = info.Category.ToString(),
                            ["is_async"] = info.IsAsync
                        });
                    }
                    JsonObject result = new JsonObject { ["commands"] = list, ["total"] = total };
                    bool truncated = total > list.Count;
                    result["truncated"] = truncated;
                    if (truncated)
                        result["note"] = filtered ? "limit lists more" : "prefix (the start of a name) or contains (a word of the name or help) finds the others; limit lists more";
                    call.Reply(result);
                });
        }

        private CtrlFunctionMethod EntityList()
        {
            return new CtrlFunctionMethod("entity.list",
                "The entities the client knows (256 slots around the player): slot, type and position. " +
                "Names need a sheet string lookup, which the entity API does not expose; use entity.get " +
                "for one entity.",
                new CtrlSchema(), true,
                call =>
                {
                    JsonArray list = new JsonArray();
                    foreach (IEntity entity in EntityManager().GetApiEntities())
                    {
                        if (entity == null)
                            continue;
                        list.Add(EntityJson(entity));
                    }
                    call.Reply(new JsonObject { ["entities"] = list, ["total"] = list.Count });
                });
        }

        private CtrlFunctionMethod EntityGet()
        {
            return new CtrlFunctionMethod("entity.get",
                "One entity by its slot: type, position, direction, front and target slot.",
                new CtrlSchema().Integer("slot", "The entity slot (0-255).", true), true,
                call =>
                {
                    int slot = Int(call.Args, "slot", -1, 0, 255);
                    if (slot < 0)
                    {
                        call.Fail("slot must be an integer from 0 to 255");
                        return;
                    }
                    foreach (IEntity entity in EntityManager().GetApiEntities())
                    {
                        if (entity == null || entity.Slot() != slot)
                            continue;
                        JsonObject result = EntityJson(entity);
                        result["dir"] = Vec3(entity.Dir);
                        result["front"] = Vec3(entity.Front);
                        result["target_slot"] = (int)entity.TargetSlot();
                        call.Reply(result);
                        return;
                    }
                    call.Reply(new JsonObject { ["ok"] = false, ["error"] = "no entity in slot " + slot });
                });
        }

        private CtrlFunctionMethod InventoryList()
        {
            return new CtrlFunctionMethod("inventory.list",
                "The inventory the client knows: hand, hotbar and bag entries with sheet id, quality, " +
                "quantity, weight and price. Item names need a sheet string lookup (often a dyn-string), " +
                "which this does not resolve; itemdetail <bag> <slot> shows one item.",
                new CtrlSchema(), true,
                call =>
                {
                    IInventoryManager inventory = Client.GetApiInventoryManager();
                    try
                    {
                        call.Reply(new JsonObject
                        {
                            ["hand"] = Entries(inventory.GetHandEntries()),
                            ["hotbar"] = Entries(inventory.GetHotbarEntries()),
                            ["bags"] = Entries(inventory.GetBagEntries())
                        });
                    }
                    catch (Exception e)
                    {
                        call.Fail("the inventory is not readable: " + e.Message);
                    }
                });
        }

        private CtrlFunctionMethod DbGet()
        {
            return new CtrlFunctionMethod("db.get",
                "One database node as an immutable snapshot: kind, value (leaves) or child names " +
                "(branches). Paths are ':'-separated, e.g. 'INVENTORY:BAG:57'; a leading 'SERVER:' is " +
                "optional.",
                new CtrlSchema()
                    .Str("path", "The node path.", true)
                    .Integer("max_children", "Child names of a branch (default 20, cap 200)."),
                true,
                call =>
                {
                    string path = Str(call.Args, "path");
                    if (path.Trim().Length == 0)
                    {
                        call.Fail("path must not be empty");
                        return;
                    }
                    int maxChildren = Int(call.Args, "max_children", 20, 1, 200);
                    IDatabaseManager database = Client.GetApiDatabaseManager();
                    if (!database.TryGetNode(path, out DbNodeInfo node))
                    {
                        call.Reply(new JsonObject { ["ok"] = false, ["error"] = "no node at '" + path + "'" });
                        return;
                    }
                    JsonObject result = new JsonObject
                    {
                        ["ok"] = true,
                        ["path"] = node.Path,
                        ["kind"] = node.Kind.ToString(),
                        ["has_value"] = node.HasValue,
                        ["child_count"] = node.ChildCount
                    };
                    if (node.HasValue)
                    {
                        result["value64"] = node.Value64;
                        result["value32"] = node.Value32;
                        result["value16"] = (int)node.Value16;
                        result["value8"] = (int)node.Value8;
                        result["value_bool"] = node.ValueBool;
                    }
                    if (node.ChildCount > 0)
                    {
                        JsonArray children = new JsonArray();
                        foreach (string name in database.GetNodeNames(path, 0, maxChildren))
                            children.Add(name);
                        result["children"] = children;
                    }
                    call.Reply(result);
                });
        }

        private CtrlFunctionMethod DbWatch()
        {
            return new CtrlFunctionMethod("db.watch",
                "Watch one database node: every value change arrives as a \"db_watch\" event with the " +
                "changed leaf path and its new value (the API dispatches synchronously on the main " +
                "thread and contains callback errors). With leafNames on a branch path, only leaves " +
                "whose own name is in the list are reported (e.g. ['TITLE','FINISHED'] under a mission " +
                "branch). One registration per path+leafNames; db.unwatch removes it, and disabling " +
                "the plugin drops all of them.",
                new CtrlSchema()
                    .Str("path", "The node path, e.g. 'UI:SAVE:CHATLOG_STATE'.", true)
                    .Strings("leafNames", "Optional leaf-name filter for a branch subscription."),
                true,
                call =>
                {
                    string path = Str(call.Args, "path");
                    if (path.Trim().Length == 0)
                    {
                        call.Fail("path must not be empty");
                        return;
                    }

                    IReadOnlyList<string> leafNames = null;
                    if (call.Args != null && call.Args["leafNames"] is JsonArray names && names.Count > 0)
                    {
                        List<string> list = new();
                        foreach (JsonNode node in names)
                            if (node is JsonValue v && v.TryGetValue(out string name) && name.Trim().Length > 0)
                                list.Add(name.Trim());
                        if (list.Count == 0)
                        {
                            call.Fail("leafNames must contain at least one non-empty name");
                            return;
                        }
                        leafNames = list;
                    }

                    if (_watchedPaths.Exists(w => WatchKey(w.Path, w.LeafNames) == WatchKey(path, leafNames)))
                    {
                        call.Reply(new JsonObject { ["ok"] = false, ["error"] = "already watching '" + path + "'" });
                        return;
                    }

                    IDatabaseManager database = Client.GetApiDatabaseManager();
                    void OnChange(string leafPath, long value) =>
                        _endpoint?.AddEvent("db_watch", new JsonObject { ["path"] = leafPath, ["value"] = value });

                    bool subscribed = leafNames == null
                        ? database.Subscribe(path, OnChange)
                        : database.Subscribe(path, leafNames, OnChange);
                    if (!subscribed)
                    {
                        call.Reply(new JsonObject { ["ok"] = false, ["error"] = "cannot watch '" + path + "': the database has no node there, or the subscription was refused" });
                        return;
                    }

                    _watchedPaths.Add((path, leafNames));
                    call.Reply(new JsonObject { ["ok"] = true, ["path"] = path, ["watching"] = _watchedPaths.Count });
                });
        }

        private CtrlFunctionMethod DbUnwatch()
        {
            return new CtrlFunctionMethod("db.unwatch",
                "Remove one db.watch subscription (pass the same leafNames used for db.watch, if any).",
                new CtrlSchema()
                    .Str("path", "The node path as passed to db.watch.", true)
                    .Strings("leafNames", "The leaf-name filter passed to db.watch, when it was a filtered branch watch."),
                false,
                call =>
                {
                    string path = Str(call.Args, "path");

                    IReadOnlyList<string> leafNames = null;
                    if (call.Args != null && call.Args["leafNames"] is JsonArray names && names.Count > 0)
                    {
                        List<string> list = new();
                        foreach (JsonNode node in names)
                            if (node is JsonValue v && v.TryGetValue(out string name) && name.Trim().Length > 0)
                                list.Add(name.Trim());
                        leafNames = list.Count > 0 ? list : null;
                    }

                    Client.GetApiDatabaseManager().Unsubscribe(path, leafNames);
                    _watchedPaths.RemoveAll(w => WatchKey(w.Path, w.LeafNames) == WatchKey(path, leafNames));
                    call.Reply(new JsonObject { ["ok"] = true, ["path"] = path, ["watching"] = _watchedPaths.Count });
                });
        }

        private static string WatchKey(string path, IReadOnlyList<string> leafNames) =>
            leafNames == null || leafNames.Count == 0 ? path : path + "|" + string.Join(",", leafNames);

        private CtrlFunctionMethod DialogList()
        {
            return new CtrlFunctionMethod("dialog.list",
                "The modal state a tool has to know before dialog.answer: whether a bot chat (dyn " +
                "dialog) is open and its uid, the trade session (id, page, entries) and the mission " +
                "session (id, page). Mission entries are not exposed by the API; 'missions' and the " +
                "mission journal read them.",
                new CtrlSchema(), true,
                call =>
                {
                    IBotChatManager bot = Client.GetApiBotChatManager();
                    List<TradeEntry> trades = null;
                    try
                    {
                        trades = bot.GetTradeList();
                    }
                    catch (Exception)
                    {
                        // no trade session: the list is not readable, the state below still is
                    }
                    call.Reply(new JsonObject
                    {
                        ["open"] = bot.IsBotChatOpen,
                        ["uid"] = bot.OpenBotChatUid,
                        ["session_id"] = bot.CurrentSessionId,
                        ["page_id"] = bot.PageId,
                        ["has_next_page"] = bot.HasNextPage,
                        ["trade_count"] = trades?.Count ?? 0,
                        ["mission_session_id"] = bot.CurrentMissionSessionId,
                        ["mission_page_id"] = bot.MissionPageId,
                        ["mission_has_next_page"] = bot.MissionHasNextPage
                    });
                });
        }

        private CtrlFunctionMethod DialogAnswer()
        {
            return new CtrlFunctionMethod("dialog.answer",
                "Act on the open bot chat: next_page (trade), start_choose_mission, next_mission_page, " +
                "pick_mission (index) or end_trade. Privileged and lease-bound: it changes game state.",
                new CtrlSchema()
                    .Choice("action", "next_page|start_choose_mission|next_mission_page|pick_mission|end_trade",
                        "What to do.", true)
                    .Integer("index", "Entry index for pick_mission."),
                false,
                call =>
                {
                    string action = Str(call.Args, "action");
                    IBotChatManager bot = Client.GetApiBotChatManager();
                    bool ok;
                    switch (action)
                    {
                        case "next_page": ok = bot.SendNextTradePage(); break;
                        case "start_choose_mission": ok = bot.SendStartChooseMission(); break;
                        case "next_mission_page": ok = bot.SendNextMissionPage(); break;
                        case "pick_mission": ok = bot.SendPickMission((byte)Int(call.Args, "index", 0, 0, 255)); break;
                        case "end_trade": ok = bot.SendEndTrade(); break;
                        default:
                            call.Fail("action is next_page, start_choose_mission, next_mission_page, pick_mission or end_trade");
                            return;
                    }
                    call.Reply(new JsonObject { ["ok"] = ok, ["action"] = action, ["open"] = bot.IsBotChatOpen });
                }) { Privileged = true };
        }

        private CtrlFunctionMethod WorldTp()
        {
            return new CtrlFunctionMethod("world.tp",
                "Write the user entity's position (x, y, z in meters); direction is kept. The server only " +
                "learns of the move while position push is enabled (state.get: position_push) - without it " +
                "the move stays local.",
                new CtrlSchema()
                    .Number("x", "X coordinate in meters.", true)
                    .Number("y", "Y coordinate in meters.", true)
                    .Number("z", "Z coordinate in meters.", true),
                false,
                call =>
                {
                    if (!TryNum(call.Args, "x", out float x) || !TryNum(call.Args, "y", out float y) || !TryNum(call.Args, "z", out float z))
                    {
                        call.Fail("x, y and z must be numbers");
                        return;
                    }
                    IUserEntity user = EntityManager().GetApiUserEntity();
                    if (user == null)
                    {
                        call.Reply(new JsonObject { ["ok"] = false, ["error"] = "no user entity (not in game?)" });
                        return;
                    }
                    Vector3 pos = user.Pos;
                    pos.X = x;
                    pos.Y = y;
                    pos.Z = z;
                    user.Pos = pos;
                    bool push = Client.IsPositionPushEnabled();
                    JsonObject result = new JsonObject
                    {
                        ["ok"] = true,
                        ["pos"] = new JsonArray { JsonValue.Create((double)x), JsonValue.Create((double)y), JsonValue.Create((double)z) },
                        ["position_push"] = push
                    };
                    if (!push)
                        result["note"] = "position push is off (ClientConfig.SendPosition): the server does not see the move";
                    call.Reply(result);
                });
        }

        /// world.go_to — walks the character to a point or an entity through the PathFinder plugin
        /// (runtime lookup, the Follower pattern; movement stays plugin-side by design). The walk
        /// starts and the answer comes at once; the completion callback answers as a world_goto event
        /// when the walker arrives (or gives up).
        private CtrlFunctionMethod WorldGoTo()
        {
            return new CtrlFunctionMethod("world.go_to",
                "Walks the character to an entity (case-insensitive substring of its display name) or " +
                "to coordinates, through the PathFinder plugin — it must be loaded and enabled. " +
                "Answers at once with target and distance; the walk runs on the client tick and reports " +
                "its outcome as a world_goto event (ok, x, y, source). Whoever else walks through the " +
                "shared Walker (e.g. Follower) fights for it — world.stop first.",
                new CtrlSchema()
                    .Str("entity", "Walk to this entity (substring of the display name, case-insensitive).")
                    .Number("x", "Target X in meters; needed when entity is absent.")
                    .Number("y", "Target Y in meters; needed when entity is absent."),
                false,
                call =>
                {
                    PathFinderBridge pathFinder = PathFinderBridge.TryCreate(Client.GetPluginManager().GetPlugin("PathFinder"));
                    if (pathFinder == null)
                    {
                        call.Fail("world.go_to needs the PathFinder plugin loaded and enabled");
                        return;
                    }
                    IUserEntity user = EntityManager().GetApiUserEntity();
                    if (user == null)
                    {
                        call.Fail("no user entity (not in game?)");
                        return;
                    }
                    string entityName = Str(call.Args, "entity");
                    float tx;
                    float ty;
                    string source;
                    if (entityName.Length > 0)
                    {
                        IEntity found = null;
                        foreach (IEntity entity in EntityManager().GetApiEntities())
                        {
                            if (entity?.GetDisplayName() != null
                                && entity.GetDisplayName().IndexOf(entityName, StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                found = entity;
                                break;
                            }
                        }
                        if (found == null)
                        {
                            call.Fail("no entity whose name contains '" + entityName + "'");
                            return;
                        }
                        tx = found.Pos.X;
                        ty = found.Pos.Y;
                        source = "entity:" + found.GetDisplayName();
                    }
                    else if (TryNum(call.Args, "x", out tx) && TryNum(call.Args, "y", out ty))
                    {
                        source = "coords";
                    }
                    else
                    {
                        call.Fail("entity or x and y are required");
                        return;
                    }
                    double distance = Math.Sqrt((tx - user.Pos.X) * (tx - user.Pos.X) + (ty - user.Pos.Y) * (ty - user.Pos.Y));
                    JsonObject target = new JsonObject
                    {
                        ["x"] = Math.Round(tx, 1),
                        ["y"] = Math.Round(ty, 1),
                        ["source"] = source,
                        ["distance_m"] = Math.Round(distance, 1)
                    };
                    if (distance < pathFinder.StopDistance)
                    {
                        target["started"] = false;
                        target["arrived"] = true;
                        call.Reply(target);
                        return;
                    }
                    float fx = tx;
                    float fy = ty;
                    if (!pathFinder.Goto(fx, fy, ok =>
                        _endpoint?.AddEvent("world_goto", new JsonObject
                        {
                            ["ok"] = ok,
                            ["x"] = Math.Round(fx, 1),
                            ["y"] = Math.Round(fy, 1),
                            ["source"] = source
                        })))
                    {
                        call.Fail("world.go_to: PathFinder could not start the walk");
                        return;
                    }
                    target["started"] = true;
                    call.Reply(target);
                }) { Privileged = true };
        }

        /// world.stop — ClearWalker on the shared Walker; documented as global, because it is.
        private CtrlFunctionMethod WorldStop()
        {
            return new CtrlFunctionMethod("world.stop",
                "Stops the current walk: cancels a running path search and drops the current path on " +
                "the shared PathFinder Walker. Whoever else walks through it (e.g. Follower) stops too.",
                new CtrlSchema(), false,
                call =>
                {
                    PathFinderBridge pathFinder = PathFinderBridge.TryCreate(Client.GetPluginManager().GetPlugin("PathFinder"));
                    if (pathFinder == null)
                    {
                        call.Fail("the PathFinder plugin is not loaded and enabled");
                        return;
                    }
                    pathFinder.Clear();
                    call.Reply(new JsonObject { ["stopped"] = true });
                }) { Privileged = true };
        }

        /// map.view — ASCII top-down view, one cell per meter, north up. Entities only for now;
        /// the optional MapData plugin adds landmarks and continent outlines later as a
        /// wire-compatible addition.
        private CtrlFunctionMethod MapView()
        {
            return new CtrlFunctionMethod("map.view",
                "An ASCII top-down view around the character: one cell per meter, north up, the user at " +
                "'@', landmarks at '*' (from the optional MapData plugin; the answer also carries the " +
                "current continent), server compass entries at 'c', and every entity the client knows at " +
                "a letter — the legend says which marker is what and how many there are.",
                new CtrlSchema()
                    .Integer("radius", "Half the view in meters (default 24, 4 to 128)."),
                true,
                call =>
                {
                    IUserEntity user = EntityManager().GetApiUserEntity();
                    if (user == null)
                    {
                        call.Fail("no user entity (not in game?)");
                        return;
                    }
                    int radius = Int(call.Args, "radius", 24, 4, 128);
                    int size = radius * 2 + 1;
                    char[,] grid = new char[size, size];
                    for (int row = 0; row < size; ++row)
                        for (int col = 0; col < size; ++col)
                            grid[row, col] = '.';
                    // Optional enrichment: landmarks and the continent come from
                    // the MapData plugin when it is loaded; null → degrade and warn once. Resolved per
                    // call — MapData's rules forbid caching across reloads.
                    MapDataBridge mapData = MapDataBridge.TryCreate(Client.GetPluginManager().GetPlugin("MapData"));
                    string continent = MapDataBridge.UnknownContinent;
                    JsonArray landmarks = new JsonArray();
                    if (mapData != null)
                    {
                        continent = mapData.Continent;
                        foreach (MapDataBridge.Landmark lm in mapData.Landmarks)
                        {
                            int col = (int)Math.Round(lm.X - user.Pos.X) + radius;
                            int row = radius - (int)Math.Round(lm.Y - user.Pos.Y);
                            if (col < 0 || col >= size || row < 0 || row >= size)
                                continue;
                            grid[row, col] = '*';
                            landmarks.Add(new JsonObject
                            {
                                ["title"] = lm.Title,
                                ["type"] = lm.Type,
                                ["type_name"] = lm.TypeName,
                                ["x"] = Math.Round(lm.X, 1),
                                ["y"] = Math.Round(lm.Y, 1)
                            });
                        }
                    }
                    else if (!_mapDataWarned)
                    {
                        _mapDataWarned = true;
                        _plugin.GetLogger().Warn("map.view: MapData plugin not loaded — no landmarks or continent in the view");
                    }
                    // Server compass entries are world units; the grid is meters.
                    int compass = 0;
                    IReadOnlyList<API.Compass.CompassEntry> compassEntries = Client.GetApiCompassManager()?.GetEntries();
                    if (compassEntries != null)
                    {
                        foreach (API.Compass.CompassEntry entry in compassEntries)
                        {
                            int col = (int)Math.Round(entry.X / 1000.0 - user.Pos.X) + radius;
                            int row = radius - (int)Math.Round(entry.Y / 1000.0 - user.Pos.Y);
                            if (col < 0 || col >= size || row < 0 || row >= size)
                                continue;
                            grid[row, col] = 'c';
                            ++compass;
                        }
                    }
                    const string letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
                    Dictionary<EntityType, char> marker = new Dictionary<EntityType, char>();
                    Dictionary<EntityType, int> counts = new Dictionary<EntityType, int>();
                    int seen = 0;
                    foreach (IEntity entity in EntityManager().GetApiEntities())
                    {
                        if (entity == null || ReferenceEquals(entity, user))
                            continue;
                        int col = (int)Math.Round(entity.Pos.X - user.Pos.X) + radius;
                        int row = radius - (int)Math.Round(entity.Pos.Y - user.Pos.Y);
                        if (col < 0 || col >= size || row < 0 || row >= size)
                            continue;
                        EntityType type = entity.GetEntityType();
                        if (!marker.ContainsKey(type))
                            marker[type] = marker.Count < letters.Length ? letters[marker.Count] : '#';
                        grid[row, col] = marker[type];
                        counts[type] = counts.TryGetValue(type, out int n) ? n + 1 : 1;
                        ++seen;
                    }
                    grid[radius, radius] = '@';
                    List<string> lines = new List<string>(size);
                    for (int row = 0; row < size; ++row)
                    {
                        StringBuilder line = new StringBuilder(size);
                        for (int col = 0; col < size; ++col)
                            line.Append(grid[row, col]);
                        lines.Add(line.ToString());
                    }
                    JsonArray legend = new JsonArray();
                    if (landmarks.Count > 0)
                        legend.Add(new JsonObject { ["char"] = "*", ["type"] = "landmark", ["count"] = landmarks.Count });
                    if (compass > 0)
                        legend.Add(new JsonObject { ["char"] = "c", ["type"] = "compass", ["count"] = compass });
                    foreach (KeyValuePair<EntityType, char> entry in marker)
                        legend.Add(new JsonObject
                        {
                            ["char"] = entry.Value.ToString(),
                            ["type"] = entry.Key.ToString(),
                            ["count"] = counts[entry.Key]
                        });
                    call.Reply(new JsonObject
                    {
                        ["x"] = Math.Round(user.Pos.X, 1),
                        ["y"] = Math.Round(user.Pos.Y, 1),
                        ["radius"] = radius,
                        ["dir"] = new JsonObject { ["x"] = Math.Round(user.Dir.X, 2), ["y"] = Math.Round(user.Dir.Y, 2) },
                        ["continent"] = continent,
                        ["entities"] = seen,
                        ["compass"] = compass,
                        ["landmarks"] = landmarks,
                        ["grid"] = string.Join("\n", lines),
                        ["legend"] = legend
                    });
                });
        }

        private CtrlFunctionMethod ClientQuit()
        {
            return new CtrlFunctionMethod("client.quit",
                "Quit the client. Registered as the quit method of the endpoint.",
                new CtrlSchema(), false,
                call =>
                {
                    bool ran = Client.PerformInternalCommand("quit", out string response);
                    call.Reply(new JsonObject { ["quitting"] = ran, ["response"] = Cap(response) });
                });
        }

        private IEntityManager EntityManager() => Client.GetApiNetworkManager().GetApiEntityManager();

        private static JsonObject EntityJson(IEntity entity)
        {
            return new JsonObject
            {
                ["slot"] = (int)entity.Slot(),
                ["type"] = entity.GetEntityType().ToString(),
                ["pos"] = Vec3(entity.Pos)
            };
        }

        private static JsonArray Entries(List<IBagEntry> entries)
        {
            JsonArray list = new JsonArray();
            if (entries == null)
                return list;
            foreach (IBagEntry entry in entries)
            {
                if (entry?.Item == null)
                    continue;
                IItemImage item = entry.Item;
                list.Add(new JsonObject
                {
                    ["index"] = (int)entry.Index,
                    ["sheet_id"] = item.GetSheetId(),
                    ["quality"] = (int)item.GetQuality(),
                    ["quantity"] = (int)item.GetQuantity(),
                    ["weight"] = item.GetWeight(),
                    ["price"] = item.GetPrice(),
                    ["worned"] = item.GetWorned()
                });
            }
            return list;
        }

        private static string Str(JsonObject args, string name) =>
            args != null && args[name] is JsonValue value && value.TryGetValue(out string text) ? text : string.Empty;

        private static int Int(JsonObject args, string name, int fallback, int min, int max)
        {
            if (args != null && args[name] is JsonValue value && value.TryGetValue(out int number))
                return Math.Max(min, Math.Min(max, number));
            return fallback;
        }

        private static bool TryNum(JsonObject args, string name, out float value)
        {
            value = 0f;
            if (args != null && args[name] is JsonValue v && v.TryGetValue(out double number))
            {
                value = (float)number;
                return true;
            }
            return false;
        }

        private static JsonArray Vec3(Vector3 value) =>
            new JsonArray { JsonValue.Create((double)value.X), JsonValue.Create((double)value.Y), JsonValue.Create((double)value.Z) };

        private static string Cap(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= MaxResponseChars)
                return text;
            return text.Substring(0, MaxResponseChars) + "... (capped)";
        }
    }
}