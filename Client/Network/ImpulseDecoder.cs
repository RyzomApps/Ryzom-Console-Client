///////////////////////////////////////////////////////////////////
// This file contains modified code from 'Ryzom - MMORPG Framework'
// http://dev.ryzom.com/projects/ryzom/
// which is released under GNU Affero General Public License.
// http://www.gnu.org/licenses/
// Copyright 2010 Winch Gate Property Limited
///////////////////////////////////////////////////////////////////

using Client.Network.Action;
using Client.Stream;
using System.Collections.Generic;

using API.Logger;

namespace Client.Network
{
    /// <summary>
    /// Interpretation of actions deserialized from a stream
    /// </summary>
    /// <summary>
    /// Unpacks the action blocks of a received packet. Per-connection: each NetworkConnection
    /// owns one decoder holding its own last-ack bookkeeping and action factory.
    /// </summary>
    internal class ImpulseDecoder
    {
        private readonly int[] LastAck0 = new int[1];
        private readonly int[] LastAck1 = new int[2];
        private readonly int[] LastAck2 = new int[4];

        private readonly ILogger _logger;
        private readonly Action.ActionFactory _actionFactory;

        /// <summary>
        /// Constructor
        /// </summary>
        public ImpulseDecoder(ILogger logger, Action.ActionFactory actionFactory)
        {
            _logger = logger;
            _actionFactory = actionFactory;
            Reset();
        }

        /// <summary>
        /// Clear the decoder for a new incoming packet
        /// </summary>
        public void Reset()
        {
            uint i;
            for (i = 0; i < 1; ++i) LastAck0[i] = -1;
            for (i = 0; i < 2; ++i) LastAck1[i] = -1;
            for (i = 0; i < 4; ++i) LastAck2[i] = -1;
        }

        /// <summary>
        /// Unpacking actions from a stream and calling the corresponding impusions
        /// </summary>
        public void Decode(BitMemoryStream inbox, int receivedPacket, int receivedAck, int nextSentPacket,
            List<ActionBase> actions)
        {
            uint level;

            for (level = 0; level < 3; ++level)
            {
                var lAck = new int[0];
                uint channel = 0;

                switch (level)
                {
                    case 0:
                        lAck = LastAck0;
                        channel = 0;
                        break;
                    case 1:
                        lAck = LastAck1;
                        channel = (uint)(receivedPacket & 1);
                        break;
                    case 2:
                        lAck = LastAck2;
                        channel = (uint)(receivedPacket & 3);
                        break;
                }

                var keep = true;
                var checkOnce = false;
                uint num = 0;

                var lastAck = lAck[channel];

                for (; ; )
                {
                    var next = false;
                    inbox.Serial(ref next);

                    if (!next)
                        break;

                    if (!checkOnce)
                    {
                        checkOnce = true;
                        keep = receivedAck >= lAck[channel];
                        if (keep)
                            lAck[channel] = nextSentPacket;
                    }

                    ++num;
                    var action = _actionFactory.Unpack(inbox);

                    if (action == null)
                    {
                        continue;
                    }

                    if (keep)
                    {
                        actions.Add(action);
                        _logger?.Debug($"ImpulseDecoder: received new impulsion {action.Code} (len={_actionFactory.Size(action)}) at level {level} (channel {channel})");
                    }
                    else
                    {
                        _logger?.Debug($"ImpulseDecoder: discarded action {action.Code} (len={_actionFactory.Size(action)}) at level {level} (channel {channel})");
                        _actionFactory.Remove(action);
                    }
                }

                if (checkOnce)
                {
                    _logger?.Debug($"ImpulseDecoder: at level {level} (channel {channel}), {num} actions{(keep ? "" : " (discarded)")} (ReceivedAck={receivedAck}/lastAck={lastAck}/nextSentPacket={nextSentPacket})");
                }
            }
        }
    }
}
