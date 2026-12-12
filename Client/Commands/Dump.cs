using API;
using API.Commands;
using Client.Config;
using System;
using System.Collections.Generic;

namespace Client.Commands
{
    /// <summary>
    /// Create a file with the current state of the client (good to report a bug)
    /// </summary>
    public class Dump : CommandBase
    {

        public override CommandCategory CmdCategory => CommandCategory.Debug;
        public override string CmdName => "dump";
        public override string CmdUsage => "[name]";
        public override string CmdDesc => "Dump the current client state (database, config, entities, inventory) to '<name>_db.rec', '<name>_config.txt', '<name>_entities.txt' and '<name>_inventory.rec' in the working directory. Without arguments the files are called 'default_...'. Useful for bug reports and debugging.";

        public override bool Run(IClient handler, string command, out string responseMsg, Dictionary<string, object> localVars)
        {
            responseMsg = "";
            if (handler is not RyzomClient ryzomClient)
                throw new Exception("Command handler is not a Ryzom client.");

            var args = GetArgs(command);

            if (args.Length > 1)
            {
                responseMsg = "Please specify less parameters.";
                return false;
            }

            var dumpName = args.Length == 1 ? args[0] : "default";

            var user = handler.GetApiNetworkManager()?.GetApiEntityManager()?.GetApiUserEntity();

            // Start the dump set with a header (when, who, where)
            try
            {
                System.IO.File.WriteAllText($"{dumpName}_dump_header.txt",
                    $"dump taken {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC\r\n" +
                    $"connection state: {handler.GetConnectionState()}\r\n" +
                    $"character: {(user != null ? $"{user.GetDisplayName()} @ {user.Pos.X:F1},{user.Pos.Y:F1},{user.Pos.Z:F1}" : "(not in game)")}\r\n");
            }
            catch (Exception e)
            {
                responseMsg = $"Could not write dump header: {e.Message}";
                return false;
            }

            // Write the DB
            if (ClientConfig.UseDatabase)
                ryzomClient.GetDatabaseManager().Write($"{dumpName}_db.rec");

            // Dump Client CFG
            try
            {
                System.IO.File.WriteAllLines($"{dumpName}_config.txt", new[]
                {
                    $"StartupHost={ClientConfig.StartupHost}",
                    $"StartupPage={ClientConfig.StartupPage}",
                    $"ApplicationServer={ClientConfig.ApplicationServer}",
                    $"LanguageCode={ClientConfig.LanguageCode}",
                    $"Username={ClientConfig.Username}",
                    $"SelectCharacter={ClientConfig.SelectCharacter}",
                    $"UserSheet={ClientConfig.UserSheet}",
                    $"Walk={ClientConfig.Walk}",
                    $"Run={ClientConfig.Run}",
                    $"NeedComputeVs={ClientConfig.NeedComputeVs}",
                    $"UpdatePackedSheet={ClientConfig.UpdatePackedSheet}",
                    $"UseDatabase={ClientConfig.UseDatabase}",
                    $"DecodeVisualProperties={ClientConfig.DecodeVisualProperties}",
                    $"UseInventory={ClientConfig.UseInventory}",
                    $"TranslateChat={ClientConfig.TranslateChat}",
                    $"DebugEnabled={ClientConfig.DebugEnabled}",
                    $"SendPosition={ClientConfig.SendPosition}",
                    $"LogToFile={ClientConfig.LogToFile}",
                    $"PrependTimestamp={ClientConfig.PrependTimestamp}",
                    $"UseProxy={ClientConfig.UseProxy}",
                    $"ProxyLoginRetries={ClientConfig.ProxyLoginRetries}",
                });
            }
            catch (Exception e)
            {
                ryzomClient.GetLogger().Warn($"dump: could not write config: {e.Message}");
            }

            // Dump entities (user + all non-empty slots)
            try
            {
                var lines = new List<string>();

                if (user != null)
                    lines.Add($"[user] slot={user.Slot()} name='{user.GetDisplayName()}' pos={user.Pos.X:F1},{user.Pos.Y:F1},{user.Pos.Z:F1} dir={user.Dir.X:F2},{user.Dir.Y:F2} target={user.TargetSlot()} dead={user.IsDead()}");

                var entities = handler.GetApiNetworkManager()?.GetApiEntityManager()?.GetApiEntities();
                if (entities != null)
                {
                    foreach (var entity in entities)
                    {
                        if (entity == null)
                            continue;

                        lines.Add($"[{entity.GetEntityType()}] slot={entity.Slot()} name='{entity.GetDisplayName()}' " +
                                   $"pos={entity.Pos.X:F1},{entity.Pos.Y:F1},{entity.Pos.Z:F1} " +
                                   $"sheet={entity.SheetId()} ds={entity.DataSetId()} target={entity.TargetSlot()} dead={entity.IsDead()}");
                    }
                }

                System.IO.File.WriteAllLines($"{dumpName}_entities.txt", lines);
            }
            catch (Exception e)
            {
                ryzomClient.GetLogger().Warn($"dump: could not write entities: {e.Message}");
            }

            if (ClientConfig.UseInventory)
                ryzomClient.GetInventoryManager().Write($"{dumpName}_inventory.rec");

            responseMsg = $"Client state dumped to {dumpName}_dump_header.txt, {dumpName}_config.txt, {dumpName}_entities.txt";
            if (ClientConfig.UseDatabase)
                responseMsg += $", {dumpName}_db.rec";
            if (ClientConfig.UseInventory)
                responseMsg += $", {dumpName}_inventory.rec";

            return true;
        }
    }
}
