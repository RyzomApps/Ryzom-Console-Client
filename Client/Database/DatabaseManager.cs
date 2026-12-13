///////////////////////////////////////////////////////////////////
// This file contains modified code from 'Ryzom - MMORPG Framework'
// http://dev.ryzom.com/projects/ryzom/
// which is released under GNU Affero General Public License.
// http://www.gnu.org/licenses/
// Copyright 2010 Winch Gate Property Limited
///////////////////////////////////////////////////////////////////

using API.Database;
using API.Logger;
using Client.Interface;
using Client.Stream;
using System;
using System.Collections.Generic;
using System.IO;
using System.Xml;

namespace Client.Database
{
    /// <summary>
	/// Class to manage a database of properties
    /// </summary>
    /// <author>Stephane Coutelas</author>
    /// <author>Nevrax France</author>
    /// <date>2002</date>
    public class DatabaseManager : IDatabaseManager
    {
        /// <summary>
        /// Verbose Mode
        /// </summary>
        public static bool VerboseDatabase = true;

        /// <summary>
        /// Database bank identifiers (please change BankNames in cpp accordingly)
        /// </summary>
        private enum BankIdentifiers { CdbPlayer = 0, CdbGuild = 1, /* CDBContinent, */ CdbOutpost = 2, /* CDBGlobal, */ NbCdbBanks = 3, InvalidCdbBank = 4 };

        /// <summary>
        /// Names of the bank identifiers
        /// </summary>
        private static readonly string[] BankNames = { "PLR", "GUILD", /* "CONTINENT", */ "OUTPOST", /* "GLOBAL", */ "<NB>", "INVALID" };

        /// <summary>True while the first database packet has not been completely processed (including branch observers)</summary>
        private bool _initInProgress;

        /// <summary>The number of "init database packet" received</summary>
        private byte _initDeltaReceived;

        /// <summary>
        /// Manages the bank names and mappings
        /// </summary>
        private readonly BankHandler _bankHandler;

        // TODO: check server and client database structures
        private readonly DatabaseNodeBranch _serverDatabase;

        private readonly DatabaseNodeBranch _rootDatabase;

        /// <summary>Pointer to the ryzom client</summary>
        private readonly RyzomClient _client;

        /// <summary>
        /// Default constructor
        /// </summary>
        public DatabaseManager(RyzomClient client)
        {
            _client = client;

            _rootDatabase = new DatabaseNodeBranch("ROOT", _client.GetLogger());
            _serverDatabase = new DatabaseNodeBranch("SERVER", _client.GetLogger());

            _bankHandler = new BankHandler((uint)BankIdentifiers.NbCdbBanks);

            _initInProgress = true;
            _initDeltaReceived = 0;
        }

        /// <summary>
        /// Return a ptr on the database node
        /// </summary>
        /// <returns>ptr on the database node</returns>
        public DatabaseNodeBranch GetServerDb() { return _serverDatabase; }

        /// <summary>
        /// Returns the root branch of the database.
        /// </summary>
        public DatabaseNodeBranch GetRootDb() { return _rootDatabase; }


        /// <summary>
        /// Build the structure of the database from a file
        /// </summary>
        /// <param name="fileName">is the name of file containing the database structure</param>
        /// <param name="progressCallBack">progress callback</param>
        public void Init(string fileName, Action progressCallBack)
        {
            try
            {
                var file = new XmlDocument();

                // Init an xml stream
                file.Load(fileName);

                // Parse the parser output!!!
                _bankHandler.ResetNodeBankMapping(); // in case the game is restarted from start
                _bankHandler.FillBankNames(BankNames, (uint)(BankIdentifiers.InvalidCdbBank + 1));

                //_serverDatabase ??= new DatabaseNodeBranch("SERVER"); // redundant?

                _serverDatabase.Init(file.DocumentElement, progressCallBack, true, _bankHandler);
            }
            catch (Exception e)
            {
                // Output error
                _client.GetLogger().Warn($"CFormLoader: Error while loading the form {fileName}: {e.Message}");
            }
        }

        /// <summary>
        /// Save a backup of the database
        /// </summary>
        /// <param name="fileName">is the name of the backup file</param>
        public void Write(string fileName)
        {
            if (_rootDatabase != null)
            {
                var f = new StreamWriter(fileName, false);

                _rootDatabase.Write(_rootDatabase.GetName(), f);
                f.Close();
            }
            else
            {
                _client.GetLogger().Warn($"<CCDBSynchronised::write> can't write {fileName} : the database has not been initialized");
            }
        }

        /// <summary>
        /// Update the database from a stream coming from the FE
        /// </summary>
        /// <param name="gc">game cycle</param>
        /// <param name="s">the stream</param>
        /// <param name="bank">The banks we want to update</param>
        public void ReadDelta(uint gc, BitMemoryStream s, uint bank)
        {
            _client.GetLogger().Debug("Update DB");

            if (_serverDatabase == null)
            {
                _client.GetLogger().Warn("<CCDBSynchronised::readDelta> the database has not been initialized");
                return;
            }

            uint propertyCount = 0;
            s.Serial(ref propertyCount, 16);

            if (VerboseDatabase)
                _client.GetLogger().Debug($"CDB: Reading delta ({propertyCount} changes)");


            for (uint i = 0; i != propertyCount; ++i)
            {
                _serverDatabase.ReadAndMapDelta(gc, s, bank, _bankHandler);
            }
        }

        /// <summary>
        /// Return true while the first database packet has not been completely received
        /// </summary>
        public bool InitInProgress() { return _initInProgress; }

        /// <summary>
        /// Reset the init state (if you relauch the game from scratch)
        /// </summary>
        public void ResetInitState() { _initDeltaReceived = 0; _initInProgress = true; WriteInitInProgressIntoUiDb(); }

        /// <summary>
        /// Called after flushObserversCalls() as it calls the observers for branches
        /// </summary>
        public void SetChangesProcessed()
        {
            if (!AllInitPacketReceived())
                return;

            _initInProgress = false;
            WriteInitInProgressIntoUiDb(); // replaced by DECLARE_INTERFACE_USER_FCT(isDBInitInProgress)
        }

        /// <summary>
        /// Notifies the observers whose observed branches were updated.
        /// C++ original: branchObservingHandler.flushObserverCalls();
        /// Branch subscriptions are batched here; leaf subscriptions already fired
        /// synchronously in the leaf observers.
        /// </summary>
        internal void FlushObserverCalls()
        {
            _branchObservingHandler.FlushObserverCalls();
        }

        /// <summary>
        /// Increment the number of "init database packet" received
        /// </summary>
        public void SetInitPacketReceived() { ++_initDeltaReceived; }

        /// <summary>
        /// Classic database + inventory
        /// </summary>
        private bool AllInitPacketReceived() { return _initDeltaReceived == 2; }

        /// <summary>
        /// replaced by DECLARE_INTERFACE_USER_FCT(isDBInitInProgress)
        /// </summary>
        private void WriteInitInProgressIntoUiDb()
        {
            //TODO: implementation of WriteInitInProgressIntoUIDB -> UI:VARIABLES:CDB_INIT_IN_PROGRESS
        }

        /// <inheritdoc />
        public void ResetBank(in uint gc, in uint bank)
        {
            //_database.ResetNode(gc, BankHandler.GetUidForBank(bank));
            _serverDatabase.ResetNode(gc, _bankHandler.GetUidForBank(bank));
        }

        /// <summary>
        /// Resolve ':'-separated path segments against the server database root.
        /// A leading SERVER: segment is accepted and stripped.
        /// </summary>
        private DatabaseNode FindServerNode(string path)
        {
            if (string.IsNullOrEmpty(path))
                return null;

            var segments = path.Split(':');
            var start = 0;
            if (segments.Length > 1 && segments[0] == "SERVER")
                start = 1;

            var branch = _serverDatabase;
            DatabaseNode node = null;
            for (var i = start; i < segments.Length; ++i)
            {
                node = branch.Find(segments[i]);
                if (node == null)
                    return null;

                branch = node as DatabaseNodeBranch;
                if (branch == null)
                    break; // leaf reached, remaining segments (if any) resolve to nothing
            }

            return node;
        }

        /// <summary>
        /// Canonical form of a resolved path: segments joined by ':' without a SERVER: prefix.
        /// </summary>
        private static string CanonicalPath(string path)
        {
            var segments = path.Split(':');
            var start = segments.Length > 1 && segments[0] == "SERVER" ? 1 : 0;
            return string.Join(":", segments, start, segments.Length - start);
        }

        /// <inheritdoc />
        public bool TryGetNode(string path, out DbNodeInfo node)
        {
            node = null;

            var resolved = FindServerNode(path);
            switch (resolved)
            {
                case DatabaseNodeLeaf leaf:
                    node = new DbNodeInfo(CanonicalPath(path), leaf.GetValue64(), true);
                    return true;
                case DatabaseNodeBranch branch:
                    node = new DbNodeInfo(CanonicalPath(path), (int)branch.NodeCount());
                    return true;
                default:
                    return false;
            }
        }

        /// <inheritdoc />
        public IReadOnlyList<string> GetNodeNames(string path, int offset = 0, int max = -1)
        {
            if (FindServerNode(path) is not DatabaseNodeBranch branch)
                return Array.Empty<string>();

            var count = branch.NodeCount();
            var names = new List<string>((int)count);
            for (uint i = 0; i < count; ++i)
            {
                var child = branch.GetNode((ushort)i);
                if (child != null)
                    names.Add(child.GetName());
            }

            names.Sort(string.CompareOrdinal);

            if (offset < 0)
                offset = 0;
            if (offset >= names.Count)
                return Array.Empty<string>();

            var take = max < 0 ? names.Count - offset : Math.Min(max, names.Count - offset);
            return names.GetRange(offset, take);
        }

        /// <inheritdoc />
        public long ReadLeaf(string path, long fallback = 0)
        {
            return TryGetNode(path, out var node) && node.Kind == DbNodeKind.Leaf ? node.Value64 : fallback;
        }

        /// <summary>
        /// Observer that forwards leaf changes to a plugin callback.
        /// Leaf subscriptions are leaf observers: Update(leaf) fires synchronously on the
        /// change, like property observers in the original client.
        /// Branch subscriptions are branch observer handles: Update(ownerBranch) is called
        /// in batch by FlushObserverCalls() at the client flush points; the callback then
        /// fires once per changed leaf.
        /// Every callback invocation is wrapped: a plugin callback bug must never propagate
        /// into the network loop or a flush round.
        /// </summary>
        private sealed class SubscriptionObserver : IPropertyObserver
        {
            private readonly Action<string, long> _onChange;
            private readonly ILogger _log;
            private DatabaseNodeBranch.IBranchObserverHandle _handle;

            public SubscriptionObserver(Action<string, long> onChange, ILogger log)
            {
                _onChange = onChange;
                _log = log;
            }

            public DatabaseNodeBranch.IBranchObserverHandle Handle
            {
                get => _handle;
                set => _handle = value;
            }

            public override void Update(DatabaseNode node)
            {
                switch (node)
                {
                    case DatabaseNodeLeaf leaf:
                        Invoke(leaf);
                        break;

                    case DatabaseNodeBranch:
                        if (_handle == null)
                            break;

                        foreach (var leaf in _handle.TakeChangedLeaves())
                            Invoke(leaf);
                        break;
                }
            }

            private void Invoke(DatabaseNodeLeaf leaf)
            {
                try
                {
                    _onChange(leaf.GetFullName(), leaf.GetValue64());
                }
                catch (Exception e)
                {
                    _log.Error($"DB subscription callback failed: {e.Message}");
                }
            }
        }

        private readonly Dictionary<string, SubscriptionObserver> _subscriptions = new();
        private readonly Dictionary<string, SubscriptionObserver> _branchSubscriptions = new();
        private readonly DatabaseBranchObservingHandler _branchObservingHandler = new();

        /// <inheritdoc />
        public bool Subscribe(string path, Action<string, long> onChange)
        {
            if (string.IsNullOrEmpty(path) || onChange == null)
                return false;

            var normalized = CanonicalPath(path);
            if (_subscriptions.ContainsKey(normalized))
                return false;

            // v1 resolves against nodes present now (branch subscriptions cover the subtree
            // through the parent-chain marking; nodes created later are picked up automatically
            // since handles live on the branch, but a cleared/rebuilt subscription branch needs
            // a re-subscribe)
            var node = FindServerNode(normalized);
            if (node == null)
                return false;

            var observer = new SubscriptionObserver(onChange, _client.GetLogger());

            if (node is DatabaseNodeBranch branch)
            {
                // deferred branch observer, C++ addBranchObserver mechanism
                var handle = _branchObservingHandler.CreateHandle(observer, branch, null);
                observer.Handle = handle;
                branch.AddBranchObserver(handle);
            }
            else if (!_serverDatabase.AddObserver(observer, new TextId(normalized)))
            {
                // direct leaf observer, synchronous
                return false;
            }

            _subscriptions[normalized] = observer;
            return true;
        }

        /// <inheritdoc />
        public bool Subscribe(string path, IReadOnlyList<string> leafNames, Action<string, long> onChange)
        {
            if (string.IsNullOrEmpty(path) || onChange == null)
                return false;

            var normalized = CanonicalPath(path);
            var key = SubscriptionKey(normalized, leafNames);
            if (_branchSubscriptions.ContainsKey(key))
                return false;

            // branch observers live on the branch node; a missing branch is not created here
            var branch = FindServerNode(normalized) as DatabaseNodeBranch;
            if (branch == null)
                return false;

            var observer = new SubscriptionObserver(onChange, _client.GetLogger());

            // deferred branch observer with leaf-name filter, C++ addBranchObserver with
            // positiveLeafNameFilter (npc_icon.cpp missionStartStopLeavesToMonitor pattern)
            var handle = _branchObservingHandler.CreateHandle(observer, branch, leafNames);
            observer.Handle = handle;
            branch.AddBranchObserver(handle);

            _branchSubscriptions[key] = observer;
            return true;
        }

        /// <inheritdoc />
        public bool Unsubscribe(string path)
        {
            if (string.IsNullOrEmpty(path))
                return false;

            var normalized = CanonicalPath(path);
            if (!_subscriptions.Remove(normalized, out var observer))
                return false;

            RemoveObserverFromNode(observer, normalized);
            observer.Dispose();
            return true;
        }

        /// <inheritdoc />
        public bool Unsubscribe(string path, IReadOnlyList<string> leafNames)
        {
            if (string.IsNullOrEmpty(path))
                return false;

            var normalized = CanonicalPath(path);
            if (!_branchSubscriptions.Remove(SubscriptionKey(normalized, leafNames), out var observer))
                return false;

            RemoveObserverFromNode(observer, normalized);
            observer.Dispose();
            return true;
        }

        /// <summary>Best-effort detach of an observer from the node it was registered on.</summary>
        private void RemoveObserverFromNode(SubscriptionObserver observer, string normalized)
        {
            // best effort: nodes may have been pruned or re-synced since Subscribe
            switch (FindServerNode(normalized))
            {
                case DatabaseNodeBranch branch:
                    branch.RemoveBranchObserver(observer);
                    break;
                case DatabaseNodeLeaf leaf:
                    leaf.RemoveObserver(observer, new TextId(normalized));
                    break;
            }
        }

        /// <summary>Dictionary key for a (branch path + leaf-name filter) subscription.</summary>
        private static string SubscriptionKey(string normalizedPath, IReadOnlyList<string> leafNames)
        {
            if (leafNames == null || leafNames.Count == 0)
                return normalizedPath;

            return normalizedPath + "|" + string.Join(",", leafNames);
        }

        /// <inheritdoc />
        public long GetProp(string name)
        {
            if (_rootDatabase == null)
                throw new Exception("EDBNotInit");

            var txtId = new TextId(name);
            return _rootDatabase.GetProp(txtId);
        }

        /// <summary>
        /// Retrieves a leaf node from the database.
        /// </summary>
        /// <param name="name">name of the data leaf node we are querying.</param>
        /// <param name="create">when true if a node cannot be found it is created.</param>
        public DatabaseNodeLeaf GetNode(string name, bool create = true)
        {
            if (string.IsNullOrEmpty(name))
            {
                return null;
            }

            var leaf = _rootDatabase.GetNode(new TextId(name), create) as DatabaseNodeLeaf;
            return leaf;
        }

        /// <summary>
        /// Retrieves a leaf node from the server database.
        /// </summary>
        /// <param name="name">name of the data leaf node we are querying.</param>
        /// <param name="create">when true if a node cannot be found it is created.</param>
        public DatabaseNodeLeaf GetServerNode(string name, bool create = true)
        {
            if (string.IsNullOrEmpty(name))
            {
                return null;
            }

            var leaf = _serverDatabase.GetNode(new TextId(name), create) as DatabaseNodeLeaf;
            return leaf;
        }

        /// <summary>
        /// Returns the specified branch node from the server database.
        /// </summary>
        /// <param name="name">The name of the branch.</param>
        internal DatabaseNodeBranch GetServerBranch(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return null;
            }

            var branch = _serverDatabase.GetNode(new TextId(name), false) as DatabaseNodeBranch;
            return branch;
        }
    }
}
