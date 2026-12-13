// This file contains modified code from 'Ryzom - MMORPG Framework'
// http://dev.ryzom.com/projects/ryzom/
// which is released under GNU Affero General Public License.
// http://www.gnu.org/licenses/
// Copyright 2010 Winch Gate Property Limited

using API.Sheet;
using Client.Stream;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace Client.Sheet
{
    public class TypeVersion
    {
        public string Type;
        public uint Version;

        public TypeVersion(string type, uint version)
        {
            Type = type;
            Version = version;
        }
    }

    /// <summary>
    /// Class to manage all sheets.
    /// </summary>
    /// <author>Guillaume PUZIN</author>
    /// <author>Nevrax France</author>
    /// <date>2001</date>
    public class SheetManager : IDisposable, ISheetManager
    {
        private readonly RyzomClient _client;

        // if you change these values please rebuild the packed_sheets with an updated sheets_packer binary.
        //   This is the only way to have correct version in both client and packed_sheets
        public static TypeVersion[] TypeVersion =
        {
            new TypeVersion("creature", 17),
            new TypeVersion("fx", 0),
            new TypeVersion("building", 2),
            new TypeVersion("sitem", 44),
            new TypeVersion("item", 44),
            new TypeVersion("plant", 5),
            new TypeVersion("death_impact", 0),
            new TypeVersion("race_stats", 3),
            new TypeVersion("light_cycle", 0),
            new TypeVersion("weather_setup", 1),
            new TypeVersion("continent", 12),
            new TypeVersion("world", 1),
            new TypeVersion("weather_function_params", 2),
            new TypeVersion("mission_icon", 0),
            new TypeVersion("sbrick", 33),
            new TypeVersion("sphrase", 4),
            new TypeVersion("skill_tree", 5),
            new TypeVersion("titles", 1),
            new TypeVersion("succes_chances_table", 1),
            new TypeVersion("automaton_list", 23),
            new TypeVersion("animset_list", 25),
            new TypeVersion("animation_fx", 4),
            new TypeVersion("id_to_string_array", 1),
            new TypeVersion("emot", 1),
            new TypeVersion("forage_source", 2),
            new TypeVersion("flora", 0),
            new TypeVersion("animation_fx_set", 3),
            new TypeVersion("attack_list", 9),
            new TypeVersion("text_emotes", 1),
            new TypeVersion("sky", 5),
            new TypeVersion("outpost", 0),
            new TypeVersion("outpost_building", 1),
            new TypeVersion("outpost_squad", 1),
            new TypeVersion("faction", 0)
        };

        /// <summary>
        /// Get all sheets (useful for other managers (skill, brick, ...))
        /// </summary>
        public SortedDictionary<SheetId, SheetManagerEntry> GetSheets()
        {
            return _entitySheetContainer;
        }

        /// <summary>
        /// Set output data path
        /// </summary>
        public void SetOutputDataPath(string dataPath)
        {
            _outputDataPath = dataPath;
        }

        /// <summary>
        /// Return output data path
        /// </summary>
        public string GetOutputDataPath()
        {
            return _outputDataPath;
        }

        /// <summary>
        /// directory where to create .packed_sheets
        /// </summary>
        private string _outputDataPath;

        /// <summary>
        /// this structure is fill by the loadForm() function and will contain all the sheets needed
        /// </summary>
        private readonly SortedDictionary<SheetId, SheetManagerEntry> _entitySheetContainer = new SortedDictionary<SheetId, SheetManagerEntry>();

        /// <summary>
        /// Constructor
        /// </summary>
        public SheetManager(RyzomClient client)
        {
            _client = client;

        }

        /// <summary>
        /// Destructor
        /// </summary>
        public void Dispose()
        {
            Release();
        }

        /// <summary>
        /// Release memory
        /// </summary>
        public void Release()
        {

            _entitySheetContainer.Clear();

        }

        /// <summary>
        /// Load all sheets
        /// </summary>
        public void Load(object callBack, bool updatePackedSheet, bool needComputeVS, bool dumpVSIndex, SheetIdFactory sheetIdFactory)
        {
            // Initialize the Sheet DB.
            LoadAllSheet(callBack, updatePackedSheet, sheetIdFactory, needComputeVS, dumpVSIndex);

            return;
        }

        /// <summary>
        /// Load all sheets
        /// </summary>
        public void LoadAllSheet(object callBack, bool updatePackedSheet, SheetIdFactory sheetIdFactory, bool needComputeVS, bool dumpVSIndex, bool forceRecompute = false, List<string> userExtensions = null)
        {

            // prepare a list of sheets extension to load.
            var extensions = new List<string>();

            uint nb = 34; // TODO size of type version

            {
                if (userExtensions == null)
                {
                    _entitySheetContainer.Clear();
                }

                var entitySheetContainer = new SortedDictionary<SheetId, SheetManagerEntry>();

                for (uint i = 0; i < nb; ++i)
                {
                    var found = false;

                    if (userExtensions != null)
                    {
                        foreach (var ext in userExtensions)
                        {
                            if (string.Compare(ext, TypeVersion[i].Type, StringComparison.OrdinalIgnoreCase) == 0)
                            {
                                found = true;
                            }
                        }
                    }
                    else
                    {
                        found = true;
                    }

                    if (found)
                    {
                        entitySheetContainer.Clear();
                        extensions.Clear();
                        extensions.Add(TypeVersion[i].Type);

                        var path = $"{TypeVersion[i].Type}.packed_sheets";

                        if (File.Exists($"./data/{path}"))
                            LoadForm(extensions, path, ref entitySheetContainer, sheetIdFactory, updatePackedSheet);

                        foreach (var (key, value) in entitySheetContainer)
                        {
                            _entitySheetContainer[key] = value;
                        }
                    }
                }
            }

            // Re-compute Visual Slot
            if (needComputeVS)
            {
                ComputeVS();
            }

            //// Compute Visual Slots

            //// Dump visual slots
            //// nb : if a new visual_slot.tab has just been generated don't forget
            //// to move it in data_common before dump.

        }

        private void LoadForm(in List<string> sheetFilters, string packedFilename, ref SortedDictionary<SheetId, SheetManagerEntry> container, SheetIdFactory _sheetIdFactory, bool updatePackedSheet = true, bool errorIfPackedSheetNotGood = true)
        {
            List<string> dictionnary = new List<string>();
            SortedDictionary<string, uint> dictionnaryIndex = new SortedDictionary<string, uint>();
            SortedDictionary<SheetId, List<uint>> dependencies = new SortedDictionary<SheetId, List<uint>>();
            List<uint> dependencyDates = new List<uint>();

            Debug.Assert(packedFilename.IndexOf(".packed_sheets", StringComparison.Ordinal) != -1);

            string packedFilenamePath = $"./data/{packedFilename}"; //Path.lookup(File.getFilename(packedFilename), false, false);

            if (string.IsNullOrEmpty(packedFilenamePath))
            {
                packedFilenamePath = packedFilename;
            }

            var ifile = new BitStreamFile();

            if (!ifile.Open(packedFilenamePath))
            {
                throw new IOException($"Can't open PackedSheet '{packedFilenamePath}'.");
            }

            // read the header
            const uint packedSheetHeader = 1347113800;
            ifile.SerialCheck(packedSheetHeader);

            const uint packedSheetVersion = 5;
            ifile.SerialCheck(packedSheetVersion);

            const uint packedSheetVersionCompatible = 0;
            ifile.SerialVersion(packedSheetVersionCompatible);

            // Read depend block size
            ifile.Serial(out uint dependBlockSize);

            //// Read the dependencies only if update packed sheet
            //// else dummy read one big block => no heavy reallocation / free
            if (dependBlockSize > 0)
            {
                ifile.SerialBuffer(out byte[] bigBlock, dependBlockSize);
            }

            // read the packed sheet data
            ifile.Serial(out uint nbEntries);
            ifile.Serial(out uint ver);

            ifile.SerialCont(out container, _client);
            ifile.Close();

            if (!updatePackedSheet)
            {
                return;
            }

            //// build a vector of the sheetFilters sheet ids (ie: "item")
            //// if there's no file, nothing to do
            //// set up the current sheet in container to remove sheet that are in the container and not in the directory anymore
            //// check if we need to create a new .pitems or just read it
            //// free the georges loader if necessary
            //// we have now to remove sheets that are in the container and not exist anymore in the sheet directories
            //// now, save the new container in the packedfile
            //// housekeeping
        }

        /// <summary>
        /// compute Visual Slots for this sheet.
        /// </summary>
        public void LoadAllSheetNoPackedSheet(object callBack, List<string> extensions, string wildcardFilter)
        {

            //  load all forms
            loadFormNoPackedSheet(extensions, _entitySheetContainer, wildcardFilter);

        }

        /// <summary>
        /// This function is used to load values from georges sheet in a quick way.
        /// NB: no packedsheet is given for load/write
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="sheetFilters">a vector of string to filter the sheet (by extension) in the case you need more than one filter</param>
        /// <param name="container">the map that will be filled by this function</param>
        /// <param name="wildcardFilter">an additional by sheet filter (must include the extension)</param>
        private static void loadFormNoPackedSheet<T>(in List<string> sheetFilters, SortedDictionary<SheetId, T> container, in string wildcardFilter)
        {
            //// make sure the CSheetId singleton has been properly initialised
            //// build a vector of the sheetFilters sheet ids (ie: "item")
            //// if there's no file, nothing to do
            //// compute sheets that needs to be recomputed
            //// For all sheets need to recompute
            //// free the georges loader if necessary
            //// housekeeping
        }

        /// <summary>
        /// Compute Visual Slots for this sheet
        /// </summary>
        public void ComputeVS()
        {
            ////	static ClassicMap< string, ushort > ProcessedItem;
            ////
            //// Open the file.

        }

        /// <summary>
        /// Processing the sheet
        /// </summary>
        /// <param name="sheet">sheet to process</param>
        public void ProcessSheet(Sheet sheet)
        {
            // For now: no op
        }

        /// <summary>
        /// From an item name and a slot, get its item, or -1 if not found
        /// </summary>
        public int GetVSIndex(string itemName, VisualSlot slot)
        {
            return -1;
        }

        /// <summary>
        /// Get a sheet from its number
        /// </summary>
        /// <param name="num">sheet number</param>
        /// <returns>pointer on the sheet according to the param or 0 if any pb</returns>
        public ISheet Get(ISheetId num)
        {
            return _entitySheetContainer.ContainsKey((SheetId)num) ? _entitySheetContainer[(SheetId)num].Sheet : null;
        }

        /// <summary>
        /// Get the number of available items for the given visual slot
        /// </summary>
        public uint GetNumItem(VisualSlot slot)
        {
            return 0;
        }

        /// <summary>
        /// Get Some information from 'typ' files.
        /// </summary>
        public void LoadTyp()
        {
        } // initTyp //

        /// <summary>
        /// Dump the visual slots
        /// </summary>
        public void DumpVisualSlots()
        {
        }

        /// <summary>
        /// Dump all visual slots indexes in a file
        /// </summary>
        public void DumpVisualSlotsIndex()
        {
        }
    }
}
