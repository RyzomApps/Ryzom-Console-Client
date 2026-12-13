///////////////////////////////////////////////////////////////////
// This file contains modified code from 'Ryzom - MMORPG Framework'
// http://dev.ryzom.com/projects/ryzom/
// which is released under GNU Affero General Public License.
// http://www.gnu.org/licenses/
// Copyright 2010 Winch Gate Property Limited
///////////////////////////////////////////////////////////////////

using API;
using API.Entity;
using Client.Messages;
using Client.Stream;
using System;
using System.Numerics;

namespace Client.Entity
{
    /// <summary>
    /// Class to manage an user entity.
    /// </summary>
    /// <author>Guillaume PUZIN</author>
    /// <author>Nevrax France</author>
    /// <date>2001</date>
    public class UserEntity : PlayerEntity, IUserEntity
    {
        private byte _selection;

        /// <summary>
        /// Constructor
        /// </summary>
        /// <param name="client">Ryzom Client</param>
        public UserEntity(RyzomClient client) : base(client)
        {

            Type = EntityType.User;
        }

        /// <inheritdoc />
        public byte GetSelection()
        {
            return _selection;
        }

        /// <inheritdoc />
        public void SetSelection(byte slot)
        {
            // the client must send the messages.
            if (_selection == slot)
            {
                return;
            }

            // The selection will be the entity to watch

            // Send the entity selected to the server.
            _client.GetApiNetworkManager().PushTarget(slot);

            SetTargetSlot(slot);

            // Change the current selection so un color the current selection.

            // Set the entity selected
            _selection = slot;

            // Update visual selection and interface

            // **** Update Target interface

            //// Set the User Target
            //// Bar Manager. Update now the Target View (so it takes VP if data available or 0... but result is immediate)

            // TODO ULU : Add RP tags
            //// update pvp tags
            //// clear web page
            //// clear mission ring
            //// clear programs
            //// increment db counter for context menu
        }

        /// <summary>
        /// New mode received -&gt; immediately change the mode for the user.
        /// </summary>
        /// <remarks>Warning: Read the position or orientation from the database when reading the mode (no more updated in updateVisualPropertyPos and updateVisualPropertyOrient).</remarks>
        protected override void UpdateVisualPropertyMode(uint gameCycle, long prop, IClient client)
        {
            // Combat Float Check
            if ((EntityMode)prop == EntityMode.CombatFloat)
            {
                client.GetLogger().Warn("UE:updateVPMode: the user should never have the COMBAT_FLOAT mode.");
                return;
            }
            // New Mode Received.
            TheoreticalMode = (EntityMode)prop;

            // TODO: Change the user mode.
        }

        public void Attack()
        {
        }

        /// <summary>
        /// Angle in the world to the front vector
        /// </summary>
        private float FrontYaw() { return (float)Math.Atan2(Front.Y, Front.X); }

        /// <summary>
        /// Send the position and orientation to the server.
        /// </summary>
        public bool SendToServer(BitMemoryStream out2, GenericMessageHeaderManager genericMessageHeaderManager, IClient client)
        {
            if (!genericMessageHeaderManager.PushNameToStream("POSITION", out2))
                throw new Exception("UE:sendToServer: unknown message named 'POSITION'.");

            // Backup the position sent.

            // Send Position & Orientation
            // core4 POSITION format is "u32 s32 s32 s32 f" - the client tick goes in front of the coordinates
            if (((RyzomClient)client).Config.Core4 && client.GetApiNetworkManager() is Network.NetworkManager networkManager)
            {
                uint tick = networkManager.GetNetworkConnection().CurrentClientTick;
                out2.Serial(ref tick);
            }

            var x = (int)(Pos.X * 1000);
            var y = (int)(Pos.Y * 1000);
            var z = (int)(Pos.Z * 1000);

            var heading = FrontYaw();

            out2.Serial(ref x);
            out2.Serial(ref y);
            out2.Serial(ref z);
            out2.Serial(ref heading);

            return true;
        }

        /// <summary>
        /// the entity target in the slot become the target of your current one.
        /// </summary>
        public void Assist(byte slot)
        {
            // Check the current target
            if (slot == Constants.InvalidSlot || slot == Slot())
            {
                return;
            }

            // Check the target
            var target = _client.GetApiNetworkManager().GetApiEntityManager().GetApiEntities()[slot];

            if (target == null)
            {
                return;
            }

            var newSlot = target.TargetSlot();

            if (newSlot == Constants.InvalidSlot || newSlot == Slot())
            {
                return;
            }

            SetSelection(newSlot);
        }

        public bool MsgForCombatPos(BitMemoryStream out2, GenericMessageHeaderManager genericMessageHeaderManager)
        {
            //// Is the user well Placed

            // Send state to server.
            if (genericMessageHeaderManager.PushNameToStream("COMBAT:VALIDATE_MELEE", out2))
            {

                var flag = (byte)1;
                out2.Serial(ref flag);
                return true;
            }

            // Do not send the msg.
            return false;
        }

        public void CorrectPos(Vector3 dest)
        {
            _client.GetLogger().Debug($"UE:correctPos: new user position {dest.X} {dest.Y} {dest.Z}");

            Pos = dest;

            // Change the user poisition.
            //// Update the primitive useful to check the user position.
            //// Get the Global position
            //// Correct the pos of the mount, if riding
        }
    }
}
