///////////////////////////////////////////////////////////////////
// This file contains modified code from 'Ryzom - MMORPG Framework'
// http://dev.ryzom.com/projects/ryzom/
// which is released under GNU Affero General Public License.
// http://www.gnu.org/licenses/
// Copyright 2010 Winch Gate Property Limited
///////////////////////////////////////////////////////////////////

namespace Client.Inventory
{
    /// <summary>
    /// Immutable wire layout of an inventory item slot for one shard generation.
    /// Decided once per client by the Core4 config switch; injected into ItemSlot instances.
    /// </summary>
    public sealed class ItemSlotLayout
    {
        /// <summary>Atys-live layout.</summary>
        public static readonly ItemSlotLayout Atys = new(false,
            new string[] { "SHEET", "QUALITY", "QUANTITY", "USER_COLOR", "CREATE_TIME", "SERIAL", "LOCKED", "WEIGHT", "NAMEID", "ENCHANT", "RM_CLASS_TYPE", "RM_FABER_STAT_TYPE", "PRICE", "RESALE_FLAG", "PREREQUISIT_VALID", "WORNED" },
            new uint[] { 32, 10, 10, 3, 32, 32, 10, 16, 32, 10, 3, 5, 32, 2, 1, 1 },
            6u);

        /// <summary>
        /// Core4 layout (inventories.cpp core4 branch): CHARAC_BUFFS/ACCESS instead of
        /// CREATE_TIME/SERIAL, PREREQUISIT_VALID before PRICE.
        /// </summary>
        public static readonly ItemSlotLayout Core4 = new(true,
            new string[] { "SHEET", "QUALITY", "QUANTITY", "USER_COLOR", "CHARAC_BUFFS", "LOCKED", "ACCESS", "WEIGHT", "NAMEID", "ENCHANT", "RM_CLASS_TYPE", "RM_FABER_STAT_TYPE", "PREREQUISIT_VALID", "PRICE", "RESALE_FLAG", "WORNED" },
            new uint[] { 32, 10, 10, 3, 8, 10, 2, 16, 32, 10, 3, 5, 1, 32, 2, 1 },
            4u);

        /// <summary>True for the core4 variant of the layout.</summary>
        public bool IsCore4 { get; }

        /// <summary>Property names in wire order (also the DB leaf names).</summary>
        public string[] ItemPropStr { get; }

        /// <summary>Bit size of each property value.</summary>
        public uint[] DataBitSize { get; }

        /// <summary>
        /// Properties serialized as plain values; core4 plain-serializes only the first 4.
        /// </summary>
        public uint PlainItemPropCount { get; }

        private ItemSlotLayout(bool core4, string[] itemPropStr, uint[] dataBitSize, uint plainItemPropCount)
        {
            IsCore4 = core4;
            ItemPropStr = itemPropStr;
            DataBitSize = dataBitSize;
            PlainItemPropCount = plainItemPropCount;
        }

        /// <summary>Select the layout for a shard generation.</summary>
        public static ItemSlotLayout For(bool core4) => core4 ? Core4 : Atys;
    }
}
