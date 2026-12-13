///////////////////////////////////////////////////////////////////
// This file contains modified code from 'Ryzom - MMORPG Framework'
// http://dev.ryzom.com/projects/ryzom/
// which is released under GNU Affero General Public License.
// http://www.gnu.org/licenses/
// Copyright 2010 Winch Gate Property Limited
///////////////////////////////////////////////////////////////////
using API;
using API.Commands;
using System;
using System.Collections.Generic;

namespace Client.Commands
{
    /// <summary>
    /// Answer a critical zone entry proposal (MISSION:ASK_ENTER_CRITICAL).
    /// C++ parity: CEnterCRZone ("enter_crzone") sends MISSION:ENTER_CRITICAL with a bool.
    /// </summary>
    public class CrZoneEnter : CommandBase
    {
        public override CommandCategory CmdCategory => CommandCategory.Npc;

        public override string CmdName => "crzoneenter";

        public override string CmdUsage => "<accept|decline>";

        public override string CmdDesc => "Answer a critical zone entry proposal: accept or decline. Run after the proposal is shown.";

        public override bool CmdAsync => true;

        public override bool Run(IClient handler, string command, out string responseMsg, Dictionary<string, object> localVars)
        {
            responseMsg = "";
            if (handler is not RyzomClient ryzomClient)
                throw new Exception("Command handler is not a Ryzom client.");

            var networkManager = ryzomClient.GetNetworkManager();
            if (!networkManager.HasPendingCrZoneProposal)
            {
                responseMsg = "No critical zone proposal pending.";
                return false;
            }

            bool accept = command.Equals("accept", System.StringComparison.OrdinalIgnoreCase);
            if (!accept && !command.Equals("decline", System.StringComparison.OrdinalIgnoreCase))
            {
                responseMsg = "Usage: crzoneenter <accept|decline>";
                return false;
            }

            if (!networkManager.SendImpulse("MISSION:ENTER_CRITICAL", out2 => out2.Bool(accept)))
            {
                responseMsg = "Could not send MISSION:ENTER_CRITICAL (not connected?).";
                return false;
            }

            networkManager.ClearPendingCrZoneProposal();
            responseMsg = accept ? "Critical zone entry accepted." : "Critical zone entry declined.";
            return true;
        }
    }
}
