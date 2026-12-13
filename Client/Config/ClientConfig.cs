///////////////////////////////////////////////////////////////////
// This file contains modified code from 'Minecraft Console Client'
// https://github.com/ORelio/Minecraft-Console-Client
// which is released under CDDL-1.0 License
// http://opensource.org/licenses/CDDL-1.0
// Copyright 2021 ORelio and Contributers
///////////////////////////////////////////////////////////////////

using Client.Helper;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using File = System.IO.File;

namespace Client.Config
{
    /// <summary>
    /// Settings of one Ryzom Console Client instance. Load once, then read.
    /// </summary>
    public sealed class ClientConfig
    {
        /// <summary>
        /// Logging
        /// </summary>
        public enum FilterModeEnum
        {
            NegativeList,
            PositiveList
        }

        // === RYZOM STUFF
        public string StartupHost { get; private set; } = "shard.ryzom.com:40916";
        public string StartupPage { get; private set; } = "/login/r2_login.php";
        public string LanguageCode { get; private set; } = "en";

        // ryzom_live -> ATYS
        // ryzom_dev -> server error: You don't have sufficient privilege to connect to YUBO now, please try later (3014)
        // ryzom_test -> server error: Your account needs a proper subscription to connect (3011)
        public string ApplicationServer { get; private set; } = "ryzom_live";

        public string Username { get; internal set; } = "";
        public string Password { get; internal set; } = "";
        public int SelectCharacter { get; internal set; } = -1;

        /// <summary>Default sheet used.</summary>
        public string UserSheet { get; internal set; } = "fyros.race_stats";

        /// <summary>Default Velocity for the Walk.</summary>
        public float Walk { get; private set; } = 1.66f;

        /// <summary>Default Velocity for the Run.</summary>
        public float Run { get; private set; } = 3.32f;

        /// <summary>True, if we want to Compute Visual Slots</summary>
        public bool NeedComputeVs { get; private set; }

        /// <summary>True, if we want to Dump Visual Slot IDs</summary>
        public bool DumpVsIndex { get; private set; }

        /// <summary>True, if we want the packed sheet to be updated if needed</summary>
        public bool UpdatePackedSheet { get; private set; }

        /// <summary>Read database updates from the stream.</summary>
        public bool UseDatabase { get; private set; }

        /// <summary>Decode visual properties from the stream.</summary>
        public bool DecodeVisualProperties { get; private set; }

        /// <summary>Read the inventory from the stream.</summary>
        public bool UseInventory { get; private set; } = true; // enabled by default; bag entries build lazily from the DB (works without sheets)

        /// <summary>
        /// Name of the generic message header file in 'data/'. Default 'msg.xml' (atys-live).
        /// For a core4 shard set 'msg_core4.xml'. The file's MD5 is part of the connection signature.
        /// </summary>
        public string MsgFile { get; private set; } = "msg.xml";

        /// <summary>
        /// Name of the database structure file in 'data/'. Default 'database.xml' (atys-live).
        /// For a core4 shard set 'database_core4.xml'. The file's MD5 is part of the connection signature.
        /// </summary>
        public string DatabaseFile { get; private set; } = "database.xml";

        /// <summary>
        /// Master switch for a core4 shard: sets the core4 data files (unless explicitly overridden
        /// by MsgFile/DatabaseFile), disables the WebIG notification thread, and switches POSITION
        /// serialization to the core4 format (client tick prefix).
        /// Fixed once the config is loaded; it decides the wire formats.
        /// </summary>
        public bool Core4 { get; private set; } = false;

        private bool _msgFileExplicit;
        private bool _databaseFileExplicit;

        /// <summary>True, if the original and NOT the translated chat messages should be displayed</summary>
        public bool TranslateChat { get; private set; } = true;

        // === NON RYZOM STUFF

        public bool DebugEnabled { get; private set; }
        public bool SendPosition { get; private set; }

        // Filtering
        public List<Regex> ChatFilters { get; } = [
            new Regex(@" [ \w\(\)]+ invoke[s]* a[n]* \w+ spell on [ \w\(\)]+\."),
            new Regex(@" You are now at full \w+\."),
            new Regex(@" [ \w\(\)]+ is now at full \w+ and no longer needs \w+ recovery spells\."),
            new Regex(@" You succesfully cast your spell\."),
        ];
        public Regex DebugFilter { get; private set; } = null;
        public FilterModeEnum FilterMode { get; private set; } = FilterModeEnum.NegativeList;

        // Logging
        public bool LogToFile { get; private set; } = false;
        //public string LogFile = "console-log.txt";
        public bool PrependTimestamp { get; private set; } = false;

        public string DiscordWebhook { get; private set; } = "";

        // Proxy
        public bool UseProxy { get; private set; } = false;
        public int ProxyLoginRetries { get; private set; } = 10;

        public long OnlineProxyListExpiration { get; private set; } = 10 * 60; // [s]

        public string[] OnlineProxyList { get; private set; } = {
            //"https://api.openproxylist.xyz/socks5.txt",
            "https://api.proxyscrape.com/?request=displayproxies&proxytype=socks5",
            //"https://proxyspace.pro/socks5.txt",
            "https://raw.githubusercontent.com/Anonym0usWork1221/Free-Proxies/main/proxy_files/socks5_proxies.txt",
            "https://raw.githubusercontent.com/hookzof/socks5_list/master/proxy.txt",
            "https://raw.githubusercontent.com/mmpx12/proxy-list/master/socks5.txt",
            "https://raw.githubusercontent.com/monosans/proxy-list/main/proxies/socks5.txt",
            //"https://raw.githubusercontent.com/monosans/proxy-list/main/proxies_anonymous/socks5.txt",
            "https://raw.githubusercontent.com/proxifly/free-proxy-list/refs/heads/main/proxies/protocols/socks5/data.txt",
            "https://raw.githubusercontent.com/roosterkid/openproxylist/main/SOCKS5_RAW.txt",
            "https://raw.githubusercontent.com/ShiftyTR/Proxy-List/master/socks5.txt",
            "https://raw.githubusercontent.com/sunny9577/proxy-scraper/master/generated/socks5_proxies.txt",
            "https://raw.githubusercontent.com/TheSpeedX/PROXY-List/master/socks5.txt",
            "https://raw.githubusercontent.com/vakhov/fresh-proxy-list/refs/heads/master/socks5.txt",
            "https://www.proxy-list.download/api/v1/get?type=socks5",
        };

        // Other Settings

        /// <summary>
        /// If it is set to ' ', any input is considered a command.
        /// </summary>
        public char InternalCmdChar { get; private set; } = '/';

        // Read : "ID", "R G B A MODE [FX]"
        public Dictionary<string, string> SystemInfoColors { get; } = new()
        {
            // OLD STUFF Here for compatibility
            {"RG", "0   0   0   255 normal"}, // Black to see when there is an error
            {"JA", "0   0   0   255 normal"}, // Black to see when there is an error
            {"BL", "0   0   0   255 normal"}, // Black to see when there is an error
            {"VE", "0   0   0   255 normal"}, // Black to see when there is an error
            {"VI", "0   0   0   255 normal"}, // Black to see when there is an error

            // NEW System Info Categories
            {"SYS", "255 255 255 255 normal"}, // Default system messages
            {"BC", "255 255 255 255 centeraround"}, // Broadcast messages
            {"TAGBC", "255 255 255 255 centeraround"}, // Tagged broadcast messages : color should remain white as some word are tagged
            {"XP", "255 255 64  255 over"}, // XP Gain
            {"SP", "255 255 64  255 over"}, // SP Gain
            {"TTL", "255 255 64  255 over"}, // Title
            {"TSK", "255 255 255 255 over"}, // Task
            {"ZON", "255 255 255 255 center"}, // Zone
            {"DG", "255 0   0   255 normal"}, // Damage to me
            {"DMG", "255 0   0   255 normal"}, // Damage to me
            {"DGP", "200 0   0   255 normal"}, // Damage to me from player
            {"DGM", "255 128 64  255 normal"}, // Damage from me
            {"MIS", "150 150 150 255 normal"}, // The opponent misses
            {"MISM", "255 255 255 255 normal"}, // I miss
            {"ITM", "0   200 0   255 over"}, // Item
            {"ITMO", "170 170 255 255 overonly"}, // Item other in group
            {"ITMF", "220 0   220 255 over"}, // Item failed
            {"SPL", "50  50  250 255 normal"}, // Spell to me
            {"SPLM", "50  150 250 255 normal"}, // Spell from me
            {"EMT", "255 150 150 255 normal"}, // Emote
            {"MTD", "255 255 0   255 over"}, // Message Of The Day
            {"FORLD", "64  255 64  255 overonly"}, // Forage Locate Deposit
            {"CHK", "255 120 60  255 center"}, // All that does not meet a condition
            {"CHKCB", "255 255  0  255 center"}, // Anything that does not meet a condition in combat (too far away, invalid target, not enough mana, etc.)
            {"PVPTM", "255 120 60  255 overonly"}, // PVP timer
            {"THM", "255 255 64  255 over misc_levelup.ps"}, // Thema finished
            {"AMB", "255 255 64  255 center"}, // Ambiance
            {"ISE", "192 208 255 255 normal"}, // Item special effect
            {"ISE2", "192 208 255 255 center"}, // Item special effect with center text (for effects without flying text)
            {"OSM", "128 160 255 255 center"}, // Outpost state message
            {"AROUND", "255 255 0 255 around"}, // Only in around channel
            {"R2_INVITE", "0 255 0 255 around"} // Ring invitation
        };

        public string WebIgMainDomain { get; private set; } = "http://app.ryzom.com";
        public int WebIgNotifInterval { get; private set; } = 10; // time in minutes
        public List<string> WebIgTrustedDomains { get; } = ["app.ryzom.com"];

        public string BrowserProxyUrl { get; private set; } = "http://localhost:8000/";
        public bool BrowserProxyEnabled { get; private set; } = false;

        public bool SaveSessionData { get; private set; } = false;

        public int MsPerTick { get; private set; } = 100;

        private ClientConfig() { }

        /// <summary>Defaults without file IO; for tests and tools.</summary>
        public static ClientConfig CreateDefault() => new();

        /// <summary>Loads an INI file and returns a new instance.</summary>
        public static ClientConfig Load(string file)
        {
            var config = new ClientConfig();
            config.LoadFromFile(file);
            return config;
        }

        /// <summary>
        /// Write an INI file with default settings; does not change any instance.
        /// </summary>
        /// <param name="settingsfile">File to (over)write</param>
        public static void WriteDefaultSettings(string settingsfile)
        {
            // Load embedded default config and adjust line break for the current operating system
            var settingsContents = string.Join(Environment.NewLine,
                Resources.client.Split(LineBreaks, StringSplitOptions.None));

            // Write configuration file with current version number
            File.WriteAllText(settingsfile,
                $"# Ryzom Console Client v{Program.Version}{Environment.NewLine}{settingsContents}", Encoding.UTF8);
        }

        /// <summary>
        /// Load settings from the given INI file into this instance
        /// </summary>
        /// <param name="file">File to load</param>
        private void LoadFromFile(string file)
        {
            ConsoleIO.WriteLogLine($"Loading settings from {Path.GetFullPath(file)}");
            if (!File.Exists(file)) return;

            try
            {
                var lines = File.ReadAllLines(file);

                foreach (var lineRaw in lines)
                {
                    var line = lineRaw.Split('#')[0]/*Split("//")[0]*/.Trim();

                    #region comments after second quotes - TODO Replace by regex
                    var firstQuotationMark = line.IndexOf('"');

                    if (firstQuotationMark > 0)
                    {
                        var secondQuotationMark = line.IndexOf('"', firstQuotationMark + 1);

                        if (secondQuotationMark > 0)
                        {
                            var commentMark = line.IndexOf('/', secondQuotationMark + 1);

                            if (secondQuotationMark < commentMark)
                            {
                                line = line[..commentMark];
                            }
                        }
                    }
                    #endregion

                    if (line.Length <= 0) continue;

                    if (line[0] == '[' && line[^1] == ']')
                    {
                        // Sections are not supported atm
                    }
                    else
                    {
                        var argName = line.Split('=')[0];
                        if (line.Length <= argName.Length + 1) continue;

                        var argValue = line[(argName.Length + 1)..];
                        LoadSingleSetting(argName, argValue);
                    }
                }
            }
            catch (IOException e)
            {
                ConsoleIO.WriteLineFormatted($"§cError loading Settings: {e.Message}");
            }
        }

        /// <summary>
        /// Load a single setting from INI file or command-line argument
        /// </summary>
        /// <param name="argName">Setting name</param>
        /// <param name="argValue">Setting value</param>
        /// <remarks>lowercase cases</remarks>
        private void LoadSingleSetting(string argName, string argValue)
        {
            argName = argName.Trim();
            argValue = argValue.Trim();

            argValue = CleanUpArgument(argValue);

            switch (argName.ToLower())
            {
                case "startuphost":
                    StartupHost = argValue;
                    return;

                case "startuppage":
                    StartupPage = argValue;
                    return;

                case "languagecode":
                    LanguageCode = argValue;
                    return;

                case "application":
                    argValue = argValue.Replace("{", "").Replace("}", "").Trim();
                    // config application string <- todo this is not good atm
                    var argValueSplit = argValue.Split();

                    ApplicationServer = CleanUpArgument(argValueSplit[0], true);
                    return;

                case "username":
                    Username = argValue;
                    return;

                case "password":
                    Password = argValue;
                    return;

                case "selectcharacter":
                    SelectCharacter = int.Parse(argValue);
                    return;

                case "debug":
                    DebugEnabled = bool.Parse(argValue);
                    return;

                case "discordwebhook":
                    DiscordWebhook = argValue;
                    return;

                case "usedatabase":
                    UseDatabase = bool.Parse(argValue);
                    break;

                case "core4":
                    Core4 = bool.Parse(argValue);
                    // auto-select the core4 data files unless explicitly configured
                    if (Core4 && !_msgFileExplicit)
                        MsgFile = "msg_core4.xml";
                    if (Core4 && !_databaseFileExplicit)
                        DatabaseFile = "database_core4.xml";
                    return;

                case "msgfile":
                    MsgFile = argValue;
                    _msgFileExplicit = true;
                    break;

                case "databasefile":
                    DatabaseFile = argValue;
                    _databaseFileExplicit = true;
                    break;

                case "decodevisualproperties":
                    DecodeVisualProperties = bool.Parse(argValue);
                    break;

                case "savesessiondata":
                    SaveSessionData = bool.Parse(argValue);
                    break;

                case "sendposition":
                    SendPosition = bool.Parse(argValue);
                    break;

                case "logtofile":
                    LogToFile = bool.Parse(argValue);
                    break;

                case "useproxy":
                    UseProxy = bool.Parse(argValue);
                    break;

                case "browserproxyurl":
                    BrowserProxyUrl = argValue;
                    break;

                case "browserproxyenabled":
                    BrowserProxyEnabled = bool.Parse(argValue);
                    break;

                //case "logfile":
                //    LogFile = argValue;
                //    break;

                case "onlineproxylist":
                    argValue = argValue.Replace("{", "").Replace("}", "").Replace("socks5://", "").Trim();
                    OnlineProxyList = argValue.Split(",");
                    break;

                case "mspertick":
                    MsPerTick = int.Parse(argValue);
                    return;

                case "useinventory":
                    UseInventory = bool.Parse(argValue);
                    break;

                case "translatechat":
                    TranslateChat = bool.Parse(argValue);
                    return;

                case "chatfilter":
                    argValue = argValue.Replace("{", "").Replace("}", "").Trim();
                    var filters = argValue.Split(",");
                    ChatFilters.Clear();
                    foreach (var filter in filters)
                    {
                        ChatFilters.Add(new Regex(CleanUpArgument(filter.Trim())));
                    }
                    return;

                default:
                    ConsoleIO.WriteLineFormatted($"§cCould not parse setting {argName} with value '{argValue}'.");
                    return;
            }
        }

        private static readonly string[] LineBreaks = ["\r\n", "\r", "\n"];

        public static string CleanUpArgument(string argValue, bool cleanEndComma = false)
        {
            if (argValue.EndsWith(';'))
            {
                argValue = argValue[..^1].Trim();
            }

            if (cleanEndComma && argValue.EndsWith(','))
            {
                argValue = argValue[..^1].Trim();
            }

            if (argValue.StartsWith('"') && argValue.EndsWith('"') ||
                argValue.StartsWith("'") && argValue.EndsWith("'"))
            {
                argValue = argValue[1..^1];
            }

            return argValue;
        }
    }
}
