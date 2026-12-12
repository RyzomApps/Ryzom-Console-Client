/// <summary>
/// Modified 2026-12-12 by RCC/API agent (Winch Gate port maintenance):
/// - observer notification iterates a snapshot (C++ notifyObservers copies its list),
///   so a callback may (un)subscribe during dispatch without corrupting the list;
/// - GetNode implementations aligned with the C++ original (cdb_leaf.cpp).
/// - nullable attribute (1-bit null flag in delta) and PACKED type support
///   (4-bit nibble count + (nibbles*4)+4 payload bits, readPackedBitCount parity).
/// </summary>
///////////////////////////////////////////////////////////////////
// This file contains modified code from 'Ryzom - MMORPG Framework'
// http://dev.ryzom.com/projects/ryzom/
// which is released under GNU Affero General Public License.
// http://www.gnu.org/licenses/
// Copyright 2010 Winch Gate Property Limited
///////////////////////////////////////////////////////////////////

using Client.Interface;
using Client.Stream;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Xml;

namespace Client.Database
{
    public class DatabaseNodeLeaf : DatabaseNode
    {
        /// <summary>property type</summary>
        private EPropType _type;

        /// <summary>C++ m_Nullable: delta carries a 1-bit null flag before the value</summary>
        private bool _nullable;

        /// <summary>
        /// gamecycle (servertick) of the last change for this value.
        /// change are made in readDelta only for change >= _LastChangeGC
        /// </summary>
        private uint _lastChangeGc;

        /// <summary>property value</summary>
        private long _property;
        private long _oldProperty;

        /// <summary>true if this value has changed</summary>
        private bool _changed;
        private DatabaseNodeBranch _Parent;

        /// <summary>
        /// bservers to call when the value really change
        /// </summary>
        readonly List<IPropertyObserver> _observers = new List<IPropertyObserver>();

        /// <summary>
        /// constructor
        /// </summary>
        public DatabaseNodeLeaf(string name)
        {
            _name = name;
        }

        /// <inheritdoc />
        internal override void Init(XmlElement node, Action progressCallBack, bool mapBanks = false, BankHandler bankHandler = null)
        {
            // Read nullable
            var nullable = node.GetAttribute("nullable");
            _nullable = nullable.Length > 0 && nullable[0] == '1';

            var type = node.GetAttribute("type");

            switch (type[0])
            {
                // IF type is an INT with n bits [1,64].
                case 'I':
                case 'U':
                    {
                        var nbBit = uint.Parse(type[1..]);

                        if (nbBit >= 1 && nbBit <= 64)
                        {
                            _type = (EPropType)nbBit;
                        }
                        else
                        {
                            RyzomClient.GetInstance().GetLogger().Warn($"CCDBNodeLeaf::init : property is an INT and should be between [1,64] but it is {nbBit} bit(s).");
                            _type = EPropType.UNKNOWN;
                        }

                        break;
                    }
                // ELSE
                case 'S':
                    {
                        var nbBit = uint.Parse(type[1..]);

                        if (nbBit >= 1 && nbBit <= 64)
                        {
                            _type = (EPropType)(nbBit + 64);
                        }
                        else
                        {
                            RyzomClient.GetInstance().GetLogger().Warn(
                                $"CCDBNodeLeaf::init : property is an SINT and should be between [1,64] but it is {nbBit} bit(s).");
                            _type = EPropType.UNKNOWN;
                        }

                        break;
                    }
                default:
                    {
                        // IF it is a TEXT.
                        if (type == "TEXT")
                        {
                            _type = EPropType.TEXT;
                        }
                        // IF it is a PACKED.
                        else if (type == "PACKED")
                        {
                            _type = EPropType.PACKED;
                        }
                        // ELSE type unknown.
                        else
                        {
                            RyzomClient.GetInstance().GetLogger().Warn($"CCDBNodeLeaf::init : type '{type}' is unknown.");
                            _type = EPropType.UNKNOWN;
                        }

                        break;
                    }
            }
        }

        /// <inheritdoc />
        internal override void ReadDelta(uint gc, BitMemoryStream f)
        {
            // If the property Type is valid.
            if (_type > EPropType.UNKNOWN && _type < EPropType.Nb_Prop_Type)
            {
                // Read the Property Value according to the Property Type.
                ulong recvd = 0;

                ulong isNull = 0;
                if (_nullable)
                {
                    f.Serial(ref isNull, 1);
                }

                uint bits = 0;
                if (isNull == 0)
                {
                    if (_type == EPropType.TEXT)
                    {
                        bits = 32;
                    }
                    else if (_type == EPropType.PACKED)
                    {
                        // C++ readPackedBitCount: 4-bit nibble count, then (nibbles*4)+4 bits payload
                        ulong nibbleCount = 0;
                        f.Serial(ref nibbleCount, 4);
                        bits = (uint)((nibbleCount << 2) + 4);
                    }
                    else if (_type <= EPropType.I64)
                    {
                        bits = (uint)_type;
                    }
                    else
                    {
                        bits = (uint)(_type - 64);
                    }

                    f.Serial(ref recvd, (int)bits);
                }

                // if the DB update is older than last DB update, abort (but after the read!!)
                if (gc < _lastChangeGc)
                {
                    return;
                }

                // bkup _oldProperty

                // setup new one
                _property = (long)recvd;

                // if signed
                if (isNull == 0 && !(_type == EPropType.TEXT || _type == EPropType.PACKED || _type <= EPropType.I64))
                {
                    // extend bit sign
                    var mask = ((long)1 << (int)bits) - 1;

                    if (_property >> (int)(bits - 1) == 1)
                    {
                        _property |= ~mask;
                    }
                }

                // bkup the date of change
                _lastChangeGc = gc;

                NotifyObservers();

            }
            else
            {
                RyzomClient.GetInstance().GetLogger().Warn($"CCDBNodeLeaf::readDelta : Property Type Unknown ('{(uint)_type}') -> not serialized.");
            }
        }

        /// <summary>
        /// Return the value of the property before the database change
        /// </summary>
        public short GetOldValue16()
        {
            return (short)(_oldProperty & 0xffff);
        }

        /// <inheritdoc cref="SetValue64"/>
        public void SetValue8(byte prop)
        {
            var newVal = (long)prop;
            SetValue64(newVal);
        }

        /// <inheritdoc cref="SetValue64"/>
        public void SetValue16(short prop)
        {
            var newVal = (long)prop;
            SetValue64(newVal);

        }

        /// <inheritdoc cref="SetValue64"/>
        internal void SetValue32(int prop)
        {
            var newVal = (long)prop;
            SetValue64(newVal);
        }

        /// <summary>
        /// Set the value of the property (set '_Changed' flag with 'true').
        /// </summary>
        public void SetValue64(long prop)
        {
            if (_property == prop) return;

            if (!_changed)
            {
                _changed = true;
            }

            _oldProperty = _property;
            _property = prop;

            // notify observer
            NotifyObservers();
        }

        /// <inheritdoc />
        internal override DatabaseNode GetNode(ushort idx)
        {
            // C++ CCDBNodeLeaf::getNode(idx) ignores the index: a leaf has no children
            // and answers with itself
            return this;
        }

        /// <inheritdoc />
        internal override long GetProp(TextId id)
        {
            // assert that there are no lines left in the textid
            Debug.Assert(id.GetCurrentIndex() == id.Size());

            // Return the property value.
            return GetValue64();
        }

        /// <summary>
        /// Find the leaf which count is specified (if found, the returned value is non-null and count is 0)
        /// </summary>
        internal override DatabaseNodeLeaf FindLeafAtCount(ref uint count)
        {
            if (count == 0)
                return this;

            --count;
            return null;
        }

        /// <inheritdoc />
        internal override DatabaseNode GetNode(TextId id, bool bCreate = true)
        {
            // C++ CCDBNodeLeaf::getNode(id), adapted for the destructive TextId.ReadNext:
            // the parent branch already consumed this leaf's name segment, so the leaf
            // matches only a fully consumed id. A leaf can never create descendants.
            return id.GetCurrentIndex() == id.Size() ? this : null;
        }

        /// <inheritdoc />
        internal override void ResetData(uint gc, bool forceReset = false)
        {
            if (forceReset)
            {
                _lastChangeGc = 0;
                SetValue64(0);
            }
            else if (gc >= _lastChangeGc)
            {
                // apply only if happens after the DB change
                _lastChangeGc = gc;
                SetValue64(0);
            }
        }

        /// <summary>
        /// Count the leaves
        /// </summary>
        /// <returns>1</returns>
        internal override uint CountLeaves()
        {
            return 1;
        }

        /// <summary>
        /// Return the value of the property
        /// </summary>
        public long GetValue64() { return _property; }

        /// <summary>
        /// Return the value of the property
        /// </summary>
        public int GetValue32()
        {
            return (int)(_property & 0xffffffff);
        }

        /// <summary>
        /// Return the value of the property
        /// </summary>
        public short GetValue16()
        {
            return (short)(_property & 0xffff);
        }

        /// <summary>
        /// Return the value of the property
        /// </summary>
        public byte GetValue8()
        {
            return (byte)(_property & 0xff);
        }

        /// <summary>
        /// Return the value of the property
        /// </summary>
        public bool GetValueBool()
        {
            return (_property != 0);
        }

        /// <inheritdoc />
        internal override void Write(string id, StreamWriter f)
        {
            f.WriteLine($"{_property}\t{id}");
        }

        /// <summary>
        /// Set the value of a property, only if gc>=_LastChangeGC
        /// </summary>
        internal bool SetPropCheckGc(uint gc, long value)
        {
            // Apply only if happens after the DB change
            if (gc < _lastChangeGc)
                return false;

            // new recent date
            _lastChangeGc = gc;

            // Set the property value (and set "_Changed" flag with 'true');
            SetValue64(value);

            return true;
        }

        /// <inheritdoc/>
        public override bool AddObserver(IPropertyObserver observer, TextId id)
        {
            _observers.Add(observer);
            return true;
        }

        /// <inheritdoc/>
        public override bool RemoveObserver(IPropertyObserver observer, TextId unnamedParameter1)
        {
            if (!_observers.Contains(observer))
                // no observer has been removed..
                return false;

            _observers.Remove(observer);
            return true;
        }

        public void NotifyObservers()
        {
            // notify observer
            // iterate over a snapshot like the C++ original (obs = _Observers): a callback
            // may subscribe/unsubscribe during dispatch; modifying _observers mid-foreach
            // would throw inside ReadDelta and kill the network loop
            switch (_observers.Count)
            {
                case 0:
                    break;
                case 1:
                    _observers[0].Update(this);
                    break;
                default:
                    foreach (var it in _observers.ToArray())
                    {
                        it.Update(this);
                    }
                    break;
            }

            // mark parent branchs
            _parent?.OnLeafChanged(this);
        }
    }
}