///////////////////////////////////////////////////////////////////
// This file contains modified code from 'Ryzom - MMORPG Framework'
// http://dev.ryzom.com/projects/ryzom/
// which is released under GNU Affero General Public License.
// http://www.gnu.org/licenses/
// Copyright 2010 Winch Gate Property Limited
///////////////////////////////////////////////////////////////////

using API.Client;
using API.Entity;
using API.Network;
using Client.Client;
using Client.Network;
using Client.Sheet;
using Client.Stream;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Timers;
using static Client.Client.DynamicStringInfo;

namespace Client.Strings
{
    /// <summary>
    /// Management for dynamically generated text from servers
    /// </summary>
    public class StringManager : IStringManager
    {
        private readonly Dictionary<uint, string> _receivedStrings = new Dictionary<uint, string>();
        private readonly HashSet<uint> _waitingStrings = new HashSet<uint>();

        private readonly Dictionary<uint, DynamicStringInfo> _receivedDynStrings = new Dictionary<uint, DynamicStringInfo>();

        private readonly Dictionary<uint, DynamicStringInfo> _waitingDynStrings = new Dictionary<uint, DynamicStringInfo>();

        /// <summary>
        /// String waiting the string value from the server.
        /// </summary>
        private readonly Dictionary<uint, StringWaiter> _stringsWaiters = new Dictionary<uint, StringWaiter>();

        /// <summary>
        /// String waiting the dynamic string value from the server.
        /// </summary>
        private readonly Dictionary<uint, StringWaiter> _dynStringsWaiters = new Dictionary<uint, StringWaiter>();

        /// <summary>
        /// Callback for string value from the server
        /// </summary>
        private readonly Dictionary<uint, StringWaitCallback> _stringsCallbacks = new Dictionary<uint, StringWaitCallback>();

        /// <summary>
        /// Callback for string value from the server as Actions
        /// </summary>
        private readonly Dictionary<uint, Action<uint, string>> _stringsActions = new Dictionary<uint, Action<uint, string>>();

        /// <summary>
        /// Callback for dynamic string value from the server
        /// </summary>
        private readonly Dictionary<uint, Action<uint, string>> _dynStringsCallbacks = new Dictionary<uint, Action<uint, string>>();

        SortedDictionary<string, SpecialWord> _SpecItem_TempMap;

        private readonly Dictionary<string, string> _dynStrings = new Dictionary<string, string>();

        private readonly List<CachedString> _cacheStringToSave = new List<CachedString>();

        private string _shardId;
        private string _languageCode;
        private bool _cacheInited;
        private string _cacheFilename;
        private uint _timestamp;

        private readonly RyzomClient _client;

        private static readonly Timer _flushTimer = new Timer();

        /// <summary>
        /// constructor
        /// </summary>
        /// <param name="client"></param>
        public StringManager(RyzomClient client)
        {
            _client = client;

            _flushTimer.Interval = 60000;
            _flushTimer.Elapsed += _flushTimer_Elapsed;
            _flushTimer.Start();
        }

        /// <summary>
        /// Raised when the flush timer elapsed and the cache should be saved
        /// </summary>
        private void _flushTimer_Elapsed(object sender, ElapsedEventArgs e)
        {
            if (!_cacheInited || _cacheFilename == null) return;

            _client.GetLogger().Debug($"Saving string cache to {Path.GetFullPath(_cacheFilename)}");

            FlushStringCache();
        }

        /// <summary>
        /// Prepare the string manager to use a persistent string cache.
        /// There is one cache file for each language and for each encountered shard.
        /// </summary>
        public void InitCache(string shardId, string languageCode)
        {
            _shardId = shardId;
            _languageCode = languageCode;

            if (_shardId != string.Empty && _languageCode != string.Empty)
                _cacheInited = true;
            else
                _cacheInited = false;
        }

        /// <summary>
        /// Clear the current string table and load the content of the cache file.
	    /// This method is called after receiving the impulse RELOAD_CACHE from IOS.
	    /// If the received timestamp and the file timestamp differ, the file cache is reseted.
        /// </summary>
        public void LoadCache(in int timestamp)
        {
            if (!_cacheInited) return;

            try
            {
                _cacheFilename = $"save/{_shardId.Split(":")[0]}.string_cache";

                _client.GetLogger().Info($"Loading string cache from {Path.GetFullPath(_cacheFilename)}");

                if (File.Exists(_cacheFilename))
                {
                    using (var fileStream = new FileStream(_cacheFilename, FileMode.Open))
                    {
                        var timeBytes = new byte[4];

                        fileStream.Read(timeBytes, 0, 4);

                        _timestamp = BitConverter.ToUInt32(timeBytes);
                    }

                    if (_timestamp != timestamp)
                    {
                        _client.GetLogger().Debug("SM: Clearing string cache : outofdate");

                        using var fileStream = new FileStream(_cacheFilename, FileMode.Create);

                        var timeBytes = BitConverter.GetBytes(timestamp);

                        fileStream.Write(timeBytes, 0, 4);
                    }
                    else
                    {
                        _client.GetLogger().Debug("SM: string cache in sync. cool");
                    }
                }
                else
                {
                    _client.GetLogger().Debug("SM: Creating string cache");

                    using var fileStream = new FileStream(_cacheFilename, FileMode.Create);

                    var timeBytes = BitConverter.GetBytes(timestamp);

                    fileStream.Write(timeBytes, 0, 4);
                }

                // clear all current data.
                _receivedStrings.Clear();
                _receivedDynStrings.Clear();

                // NB : we keep the waiting strings and dyn strings

                // insert the empty string.
                _receivedStrings.Add(0, "");

                // load the cache file
                using var fileStream2 = new FileStream(_cacheFilename, FileMode.Open);

                var timeBytes2 = new byte[4];

                fileStream2.Read(timeBytes2, 0, 4);

                _timestamp = BitConverter.ToUInt32(timeBytes2);

                while (fileStream2.Position < fileStream2.Length)
                {
                    var idBytes = new byte[4];

                    fileStream2.Read(idBytes);

                    var lenBytes = new byte[4];

                    fileStream2.Read(lenBytes);

                    var len = BitConverter.ToUInt32(lenBytes);

                    var strBytes = new byte[len * 2];

                    fileStream2.Read(strBytes);

                    var id = BitConverter.ToUInt32(idBytes);
                    var str = Encoding.UTF8.GetString(strBytes).Replace("\0", "");

                    _client.GetLogger().Debug($"SM: loading string [{id}] as [{str}] in cache");

                    _receivedStrings.TryAdd(id, str);
                }
            }
            catch (Exception e)
            {
                _client.GetLogger().Warn($"SM: loadCache failed, cache deactivated, exception : {e.GetType().Name} {e.Message}");

                // deactivated cache.
                _cacheFilename = "";
            }
        }

        /// <summary>
        /// Force the cache to be saved
        /// </summary>
        public void FlushStringCache()
        {
            if (_cacheStringToSave.Count <= 0) return;

            using var fileStream = new FileStream(_cacheFilename, FileMode.Append);

            foreach (var cacheString in _cacheStringToSave)
            {
                var idBytes = BitConverter.GetBytes(cacheString.StringId);
                var lenBytes = BitConverter.GetBytes(cacheString.String.Length);
                var strChars = cacheString.String.ToCharArray();

                fileStream.Write(idBytes);
                fileStream.Write(lenBytes);

                foreach (var c in strChars)
                {
                    var bytes = BitConverter.GetBytes(c);
                    fileStream.Write(bytes);
                }
            }

            _cacheStringToSave.Clear();
        }

        /// <summary>
        /// extract the dynamic string from the stream and check if it is complete
        /// </summary>
        public void ReceiveDynString(BitMemoryStream bms, NetworkManager networkManager)
        {
            var dynInfo = new DynamicStringInfo { Status = StringStatus.Received };

            // read the dynamic string Id
            uint dynId = 0;
            bms.Serial(ref dynId);

            // read the base string Id
            uint stringId = 0;
            bms.Serial(ref stringId);
            dynInfo.StringId = stringId;

            // try to build the string
            dynInfo.Message = bms;
            BuildDynString(dynInfo, networkManager);

            if (dynInfo.Status == StringStatus.Complete)
            {
                _client.GetLogger()?.Debug($"DynString {dynId} available : [{dynInfo.String}]");

                _receivedDynStrings[dynId] = dynInfo;

                _waitingDynStrings.Remove(dynId);

                // update the waiting dyn strings
                if (_dynStringsWaiters.ContainsKey(dynId))
                {
                    _dynStringsWaiters[dynId].Result = dynInfo.String;
                    _dynStringsWaiters.Remove(dynId);
                }

                // callback the waiting dyn strings
                if (_dynStringsCallbacks.ContainsKey(dynId))
                {
                    _dynStringsCallbacks[dynId](dynId, dynInfo.String);
                    _dynStringsCallbacks.Remove(dynId);
                }
            }
            else
                _waitingDynStrings.TryAdd(dynId, dynInfo);

            // Fire an Event
            _client.Plugins.OnPhraseSend(dynInfo);
        }

        /// <summary>
        /// assemble the dynamic string from DynamicStringInfo
        /// </summary>
        private bool BuildDynString(DynamicStringInfo dynInfo, NetworkManager networkManager)
        {
            if (dynInfo.Status == StringStatus.Received)
            {
                if (!GetString(dynInfo.StringId, out dynInfo.String, ((RyzomClient)_client).GetNetworkManager()))
                {
                    return false;
                }

                for (var i = 0; i < dynInfo.String.Length - 1; i++)
                {
                    var character = dynInfo.String[i];

                    if (character != '%') continue;

                    i++;
                    character = dynInfo.String[i];

                    if (character == '%') continue;

                    // we have a replacement point.
                    var param = new ParamValue
                    {
                        ReplacementPoint = i - 1 //(character - 1) - dynInfo.String.begin();
                    };

                    switch (character)
                    {
                        case 's':
                            param.Type = ParamType.StringID;
                            try
                            {
                                param.StringId = 0;
                                dynInfo.Message.Serial(ref param.StringId);
                            }
                            catch (Exception)
                            {
                                // ignored
                            }

                            break;

                        case 'i':
                            param.Type = ParamType.Integer;
                            try
                            {
                                param.Integer = 0;
                                dynInfo.Message.Serial(ref param.Integer);
                            }
                            catch (Exception)
                            {
                                // ignored
                            }

                            break;

                        case 't':
                            param.Type = ParamType.Time;
                            try
                            {
                                param.Time = 0;
                                dynInfo.Message.Serial(ref param.Time);
                            }
                            catch (Exception)
                            {
                                // ignored
                            }

                            break;

                        case '$':
                            param.Type = ParamType.Money;
                            try
                            {
                                param.Money = 0;
                                var moneyArr = new byte[64];
                                dynInfo.Message.Serial(ref moneyArr);
                                param.Money = BitConverter.ToUInt64(moneyArr);
                            }
                            catch (Exception)
                            {
                                // ignored
                            }

                            break;

                        case 'm':
                            param.Type = ParamType.DynStringID;
                            try
                            {
                                param.DynStringId = 0;
                                dynInfo.Message.Serial(ref param.DynStringId);
                            }
                            catch (Exception)
                            {
                                // ignored
                            }

                            break;

                        default:
                            _client.GetLogger().Warn($"Error: unknown replacement tag {character}");
                            return false;
                    }

                    dynInfo.Params.Add(param);
                }

                dynInfo.Status = StringStatus.Serialized;
            }

            switch (dynInfo.Status)
            {
                case StringStatus.Serialized:
                    {
                        // try to retreive all string parameter to build the string.
                        var temp = new StringBuilder();

                        var move = 0;

                        foreach (var param in dynInfo.Params)
                        {
                            switch (param.Type)
                            {
                                case ParamType.StringID:
                                    {
                                        if (!GetString(param.StringId, out var str, ((RyzomClient)_client).GetNetworkManager()))
                                            return false;

                                        var p1 = str.IndexOf('[');

                                        if (p1 != -1)
                                        {
                                            // TODO GetLocalizedName 
                                        }

                                        if (str.Length != 0 && networkManager.PlayerSelectedHomeShardNameWithParenthesis.Length > 0)
                                        {
                                            // fast pre-test
                                            if (str[^1] == ')')
                                            {
                                                if (str.Length > networkManager.PlayerSelectedHomeShardNameWithParenthesis.Length)
                                                {
                                                    var len = networkManager.PlayerSelectedHomeShardNameWithParenthesis.Length;
                                                    var start = str.Length - len;

                                                    // Unicode case-insensitive compare two same-sized strings
                                                    if (string.Compare(str.Substring(start, len), networkManager.PlayerSelectedHomeShardNameWithParenthesis, StringComparison.OrdinalIgnoreCase) == 0)
                                                        str = str[start..];
                                                }
                                            }
                                        }

                                        var pos = str.IndexOf('$');

                                        if (str.Length > 0 && pos != -1)
                                        {
                                            str = EntityHelper.RemoveTitleFromName(str);
                                        }

                                        if (str.Length > 2 && str[0] == '<' && str[1] == '#')
                                        {
                                            str = char.ToUpper(str[2]) + str[3..];
                                        }

                                        // append this string
                                        temp.Append(dynInfo.String[move..param.ReplacementPoint]);
                                        temp.Append(str);
                                        move = param.ReplacementPoint + 2;
                                    }
                                    break;

                                case ParamType.Integer:
                                    {
                                        var str = $"{param.Integer}";
                                        temp.Append(dynInfo.String[move..param.ReplacementPoint]);
                                        temp.Append(str);
                                        move = param.ReplacementPoint + 2;
                                    }
                                    break;

                                case ParamType.Time:
                                    {
                                        var str = $"{param.Time}";
                                        temp.Append(dynInfo.String[move..param.ReplacementPoint]);
                                        temp.Append(str);
                                        move = param.ReplacementPoint + 2;
                                    }
                                    break;

                                case ParamType.Money:
                                    {
                                        var str = $"{param.Money}";
                                        temp.Append(dynInfo.String[move..param.ReplacementPoint]);
                                        temp.Append(str);
                                        move = param.ReplacementPoint + 2;
                                    }
                                    break;

                                case ParamType.DynStringID:
                                    {
                                        if (!GetDynString(param.DynStringId, out var dynStr, networkManager))
                                            return false;

                                        var str = $"{dynStr}";
                                        temp.Append(dynInfo.String[move..param.ReplacementPoint]);
                                        temp.Append(str);
                                        move = param.ReplacementPoint + 2;
                                    }
                                    break;

                                default:
                                    _client.GetLogger().Warn("Unknown parameter type.");
                                    break;
                            }
                        }

                        // append the rest of the string
                        temp.Append(dynInfo.String[move..]);

                        // apply any 'delete' character in the string and replace double '%'
                        temp = temp.Replace($"{(char)8}", "");
                        temp = temp.Replace("%%", "");

                        dynInfo.Status = StringStatus.Complete;
                        dynInfo.Message = null;
                        dynInfo.String = temp.ToString();
                        return true;
                    }

                case StringStatus.Complete:
                    return true;

                default:
                    _client.GetLogger()?.Warn($"Inconsistent dyn string status : {dynInfo.Status}");
                    return false;
            }
        }

        public bool GetDynString(uint dynStringId, out string result, INetworkManager networkManager)
        {
            result = "";

            if (dynStringId == 0)
                return true;

            if (_receivedDynStrings.TryGetValue(dynStringId, out var s))
            {
                result = s.String;

                // security/antiloop checking
                if (!_waitingDynStrings.ContainsKey(dynStringId))
                    return true;

                _client.GetLogger()?.Warn(
                    $"CStringManager::getDynString : the string {dynStringId} is received but still in _WaintingDynStrings !");
                _waitingDynStrings.Remove(dynStringId);

                return true;
            }

            if (!_waitingDynStrings.ContainsKey(dynStringId))
            {
                result = "";
                return false;
            }

            if (BuildDynString(_waitingDynStrings[dynStringId], (NetworkManager)networkManager))
            {
                result = _waitingDynStrings[dynStringId].String;
                _receivedDynStrings.Add(dynStringId, _waitingDynStrings[dynStringId]);
                _waitingDynStrings.Remove(dynStringId);

                return true;
            }

            result = "";

            return false;
        }

        /// <inheritdoc cref="GetString(uint, out string, NetworkManager)"/>
        public bool GetString(uint stringId, out string result, INetworkManager networkManager)
        {
            if (networkManager is NetworkManager manager)
                return GetString(stringId, out result, manager);

            throw new NotImplementedException("GetString can only be executed with a Networkmanager.");
        }

        /// <summary>
        /// request the stringId from the local cache or if missing ask the server
        /// </summary>
        public bool GetString(uint stringId, out string result, NetworkManager networkManager)
        {
            if (!_receivedStrings.ContainsKey(stringId))
            {
                if (!_waitingStrings.Contains(stringId))
                {
                    _waitingStrings.Add(stringId);

                    var bms = new BitMemoryStream();
                    const string msgType = "STRING_MANAGER:STRING_RQ";

                    if (networkManager.GetMessageHeaderManager().PushNameToStream(msgType, bms))
                    {
                        bms.Serial(ref stringId);
                        networkManager.Push(bms);
                        _client.GetLogger()?.Debug(
                            $"<CStringManagerClient.getString> sending 'STRING_MANAGER:STRING_RQ' message to server for stringId {stringId}");
                    }
                    else
                    {
                        _client.GetLogger()?.Warn(
                            "<CStringManagerClient.getString> unknown message name 'STRING_MANAGER:STRING_RQ'");
                    }
                }

                result = string.Empty;

                return false;
            }

            result = _receivedStrings[stringId];

            if (result.Length <= 9 || result[..9] != "<missing:") return true;

            if (_dynStrings.ContainsKey(result[9..^1]))
            {
                result = _dynStrings[result[9..^1]];
            }

            return true;
        }

        internal void ReceiveString(uint stringId, string str, NetworkManager networkManager)
        {
            if (_waitingStrings.Contains(stringId))
            {
                _waitingStrings.Remove(stringId);
            }

            var updateCache = true;

            if (_receivedStrings.ContainsKey(stringId))
            {
                _client.GetLogger().Warn($"Receiving stringID {stringId} ({str}), already in received string ({_receivedStrings[stringId]}), replacing with new value.");

                if (_receivedStrings[stringId] != str)
                    _receivedStrings[stringId] = str;
                else
                    updateCache = false;
            }
            else
            {
                _receivedStrings.Add(stringId, str);
            }

            if (updateCache)
            {
                // update the string cache. DON'T SAVE now cause
                if (_cacheInited && _cacheFilename.Length > 0)
                {
                    var cs = new CachedString
                    {
                        StringId = stringId,
                        String = str
                    };
                    _cacheStringToSave.Add(cs);
                }
            }

            // update the waiting strings
            if (_stringsWaiters.ContainsKey(stringId))
            {
                _stringsWaiters[stringId].Result = str;
                _stringsWaiters.Remove(stringId);
            }

            // callback the waiter
            if (_stringsCallbacks.ContainsKey(stringId))
            {
                _stringsCallbacks[stringId].OnStringAvailable(stringId, str);
                _stringsCallbacks.Remove(stringId);
            }

            // callback the waiter
            if (_stringsActions.ContainsKey(stringId))
            {
                _stringsActions[stringId](stringId, str);
                _stringsActions.Remove(stringId);
            }

            // try to complete any pending dyn string
            bool restartLoop;

            do
            {
                restartLoop = false;

                foreach (var (dynStringId, _) in _waitingDynStrings)
                {
                    if (!GetDynString(dynStringId, out var value, networkManager))
                        continue;

                    _client.GetLogger().Debug($"DynString {dynStringId} available : [{value}]");

                    // this dyn string is now complete !
                    // update the waiting dyn strings
                    // update the waiting strings
                    if (_dynStringsWaiters.ContainsKey(dynStringId))
                    {
                        _dynStringsWaiters[dynStringId].Result = str;
                        _dynStringsWaiters.Remove(dynStringId);
                    }

                    // callback the waiting dyn strings
                    if (_dynStringsCallbacks.ContainsKey(dynStringId))
                    {
                        _dynStringsCallbacks[dynStringId](dynStringId, value);
                        _dynStringsCallbacks.Remove(dynStringId);
                    }

                    restartLoop = true;
                    break;
                }
            } while (restartLoop);
        }

        /// <summary>
        /// Wait for a string or fire the action if the string is already present
        /// </summary>
        public void WaitString(in uint stringId, Action<uint, string> callback, NetworkManager networkManager)
        {
            if (GetString(stringId, out var value, networkManager))
            {
                callback(stringId, value);
            }
            else
            {
                if (_stringsActions.ContainsKey(stringId))
                {
                    _stringsActions[stringId] = callback;
                }
                else
                {
                    _stringsActions.TryAdd(stringId, callback);
                }
            }
        }

        /// <summary>
        /// Wait for a string or fire the action if the string is already present
        /// </summary>
        public void WaitString(in uint stringId, StringWaitCallback callback, NetworkManager networkManager)
        {
            if (GetString(stringId, out var value, networkManager))
            {
                callback.OnStringAvailable(stringId, value);
            }
            else
            {
                _stringsCallbacks[stringId] = callback;
            }
        }

        public void WaitDynString(uint stringId, Action<uint, string> callback, NetworkManager networkManager)
        {
            if (GetDynString(stringId, out var value, networkManager))
            {
                callback(stringId, value);
            }
            else
            {
                _dynStringsCallbacks[stringId] = callback;
            }
        }

        /// <summary>
        /// Get the Localized Name of the SPhrase.
        /// </summary>
        public string GetSPhraseLocalizedName(SheetId id)
        {
            return GetSpecialWord(id.ToString());
        }

        /// <summary>
        /// Get the Localized name
        /// </summary>
        public string GetLocalizedName(in string uctext)
        {
            var text = uctext;
            var defaultText = "";

            if (text[0] != '[')
                return uctext;

            var textLocalizations = text[1..].Split('[');

            if (textLocalizations.Length <= 0)
                return !string.IsNullOrEmpty(defaultText) ? defaultText : uctext;

            for (uint i = 0; i < textLocalizations.Length; i++)
            {
                if (textLocalizations[i][..3] == $"{CultureInfo.CurrentCulture.TwoLetterISOLanguageName}]")
                {
                    defaultText = textLocalizations[i][3..];
                    return defaultText;
                }

                if (textLocalizations[i][..3] == "wk]")
                {
                    defaultText = textLocalizations[i][3..];
                }
            }

            return !string.IsNullOrEmpty(defaultText) ? defaultText : uctext;
        }

        public string GetSpecialWord(string label, bool women = false)
        {
            if (label.Length == 0)
            {
                return "";
            }

            if (label[0] == '#')
            {
                return GetLocalizedName(label[1..]);
            }

            // avoid case problems
            var lwrLabel = label.ToLower();

            //else

            var badString = $"<NotExist:{lwrLabel}>";
            return badString;
        }

        public string GetCreatureLocalizedName(SheetId sheetId)
        {
            // TODO: Implementation of localized creature name
            return $"{sheetId}";
        }
    }
}