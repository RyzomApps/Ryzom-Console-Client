///////////////////////////////////////////////////////////////////
// This file contains modified code from 'Ryzom - MMORPG Framework'
// http://dev.ryzom.com/projects/ryzom/
// which is released under GNU Affero General Public License.
// http://www.gnu.org/licenses/
// Copyright 2010 Winch Gate Property Limited
///////////////////////////////////////////////////////////////////

using Client.Interface;
using System.Collections.Generic;
using System.Linq;

namespace Client.Database
{
    /// <summary>
    /// Manages the database branch observers, C# port of NLMISC::CCDBBranchObservingHandler.
    /// When a leaf changes, the branch chain marks matching observer handles as notifiable
    /// (DatabaseNodeBranch.OnLeafChanged); the marked observers are invoked in a batch by
    /// FlushObserverCalls() at the client's flush points (after each DB delta batch, before
    /// SetChangesProcessed — same flow as the original client).
    /// Unlike leaf observers (synchronous), branch observers are deferred like this.
    /// </summary>
    public class DatabaseBranchObservingHandler
    {
        private const int MaxObsLst = 2;

        private readonly LinkedList<DatabaseNodeBranch.IBranchObserverHandle>[] _flushableObservers =
        [
            new LinkedList<DatabaseNodeBranch.IBranchObserverHandle>(),
            new LinkedList<DatabaseNodeBranch.IBranchObserverHandle>()
        ];

        private int _currentList;
        private DatabaseNodeBranch.IBranchObserverHandle _currentHandle;

        /// <summary>
        /// Creates an observer handle for a branch observer.
        /// positiveLeafNameFilter: optional list of leaf names (single segments) to watch;
        /// null or empty watches every leaf under the owner branch (C++ positiveLeafNameFilter).
        /// </summary>
        public DatabaseNodeBranch.IBranchObserverHandle CreateHandle(IPropertyObserver observer, DatabaseNodeBranch owner, IReadOnlyList<string> positiveLeafNameFilter = null)
        {
            return new BranchObserverHandle(observer, owner, this, positiveLeafNameFilter);
        }

        /// <summary>
        /// Notifies the marked observers and flushes the lists. Drains in a loop like the
        /// original: updates that change the database again flush their own marks in the
        /// same call.
        /// </summary>
        public void FlushObserverCalls()
        {
            bool flushed;

            do
            {
                flushed = false;
                var oldList = _currentList;
                _currentList = 1 - _currentList;

                var entry = _flushableObservers[oldList].First;
                while (entry != null)
                {
                    var next = entry.Next;
                    var handle = entry.Value;
                    _currentHandle = handle;

                    if (handle.Observer() != null)
                        handle.Observer().Update(handle.Owner());

                    // Update might have removed it
                    if (handle.InList(oldList))
                        handle.RemoveFromFlushableList(oldList);

                    _currentHandle = null;
                    flushed = true;
                    entry = next;
                }
            }
            while (flushed);
        }

        public void Reset()
        {
            _currentList = 0;
            _currentHandle = null;

            foreach (var list in _flushableObservers)
                list.Clear();
        }

        internal void MarkFlushable(DatabaseNodeBranch.IBranchObserverHandle handle)
        {
            handle.AddToFlushableList();
        }

        /// <summary>
        /// Handle to a branch observer: stores the owner branch and the observer, remembers
        /// per list if it is already queued, and collects the leaves that changed since its
        /// last flush so observers can report exact leaf changes.
        /// </summary>
        private sealed class BranchObserverHandle : DatabaseNodeBranch.IBranchObserverHandle
        {
            private readonly bool[] _inList = new bool[MaxObsLst];
            private readonly IReadOnlyList<string> _observedLeaves;
            private readonly HashSet<DatabaseNodeLeaf> _changedLeaves = new();

            private readonly DatabaseNodeBranch _owner;
            private readonly IPropertyObserver _observer;
            private readonly DatabaseBranchObservingHandler _handler;

            public BranchObserverHandle(IPropertyObserver observer, DatabaseNodeBranch owner, DatabaseBranchObservingHandler handler, IReadOnlyList<string> positiveLeafNameFilter)
            {
                _observer = observer;
                _owner = owner;
                _handler = handler;
                _observedLeaves = positiveLeafNameFilter;
            }

            public IPropertyObserver Observer() => _observer;

            public DatabaseNodeBranch Owner() => _owner;

            public bool ObservesLeaf(string leafName)
            {
                if (_observedLeaves == null || _observedLeaves.Count == 0)
                    return true;

                return _observedLeaves.Contains(leafName);
            }

            public void LeafMarked(DatabaseNodeLeaf leaf)
            {
                _changedLeaves.Add(leaf);
            }

            /// <summary>
            /// Takes (and clears) the leaves changed since the last flush; empty for observers
            /// that only use the branch node itself.
            /// </summary>
            public IReadOnlyCollection<DatabaseNodeLeaf> TakeChangedLeaves()
            {
                if (_changedLeaves.Count == 0)
                    return System.Array.Empty<DatabaseNodeLeaf>();

                var taken = new List<DatabaseNodeLeaf>(_changedLeaves);
                _changedLeaves.Clear();
                return taken;
            }

            public bool InList(int list) => _inList[list];

            public void AddToFlushableList()
            {
                var list = _handler._currentList;

                if (_inList[list])
                    return;

                _handler._flushableObservers[list].AddLast(this);
                _inList[list] = true;
            }

            public void RemoveFromFlushableList()
            {
                for (var list = 0; list < MaxObsLst; ++list)
                    RemoveFromFlushableList(list);
            }

            public void RemoveFromFlushableList(int list)
            {
                if (!_inList[list])
                    return;

                var entry = _handler._flushableObservers[list].First;
                while (entry != null)
                {
                    if (entry.Value == this)
                    {
                        _handler._flushableObservers[list].Remove(entry);
                        break;
                    }

                    entry = entry.Next;
                }

                _inList[list] = false;
            }
        }
    }
}
