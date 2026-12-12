/// <summary>
/// Modified 2026-12-12 by RCC/API agent (Winch Gate port maintenance):
/// core4-gated KnownSlot read - the deployed core4 server serials CSPhraseSlot::KnownSlot
/// as uint32 (repo C++ source says uint16; the deployed build differs).
/// </summary>
///////////////////////////////////////////////////////////////////
// This file contains modified code from 'Ryzom - MMORPG Framework'
// http://dev.ryzom.com/projects/ryzom/
// which is released under GNU Affero General Public License.
// http://www.gnu.org/licenses/
// Copyright 2010 Winch Gate Property Limited
///////////////////////////////////////////////////////////////////

using Client.Config;
using Client.Sheet;
using Client.Stream;

namespace Client.Phrase
{
    /// <summary>Tuple Sabrina / Known Slot</summary>
    /// <author>Lionel Berenguier</author>
    /// <author>Nevrax France</author>
    /// <date>2003</date>
    public class PhraseSlot
    {
        internal PhraseCom Phrase;
        internal ushort KnownSlot;
        internal SheetId PhraseSheetId;

        /// <summary>
        /// This serial is made for server->client com
        /// </summary>
        public static PhraseSlot Serial(BitMemoryStream impulse, SheetIdFactory sheetIdFactory)
        {
            var ret = new PhraseSlot();
            PhraseCom.Serial(ref ret.Phrase, impulse, sheetIdFactory);
            if (ClientConfig.Core4)
            {
                // the deployed core4 server serials KnownSlot as uint32 (its CSPhraseSlot::serial
                // predates the 16-bit narrowing found in the core4 source tree)
                uint knownSlot = 0;
                impulse.Serial(ref knownSlot);
                ret.KnownSlot = (ushort)knownSlot;
            }
            else
            {
                impulse.Serial(ref ret.KnownSlot);
            }

            uint sheetid = 0;
            impulse.Serial(ref sheetid);

            ret.PhraseSheetId = (SheetId)sheetIdFactory.SheetId(sheetid);

            return ret;
        }
    }
}
