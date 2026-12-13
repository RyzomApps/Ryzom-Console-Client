using API;
using API.Exceptions;
using API.Helper;
using API.Plugins;
using API.Plugins.Interfaces;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Client.Plugins
{
    public sealed class PluginLoader : IPluginLoader
    {
        /// <inheritdoc/>
        public IClient Handler { get; set; }

        private readonly List<string> _fileFilters = new List<string> { @"\.dll$", @"\.nupkg$" };

        private readonly Dictionary<string, PluginClassLoader> _loaders = new Dictionary<string, PluginClassLoader>();

        public PluginLoader(IClient instance)
        {
            Validate.NotNull(instance, "Server cannot be null");
            Handler = instance;
        }

        /// <inheritdoc/>
        public IPlugin LoadPlugin(FileInfo file)
        {
            Validate.NotNull(file, "File cannot be null");

            if (!file.Exists)
            {
                throw new InvalidPluginException(new FileNotFoundException($"{file.FullName} does not exist"));
            }

            PluginDescriptionFile description;
            try
            {
                description = GetPluginDescription(file);
            }
            catch (InvalidDescriptionException ex)
            {
                throw new InvalidPluginException(ex);
            }

            var parentFile = file.Directory?.Parent;
            var dataFolder = new DirectoryInfo($"{parentFile}/plugins/{description.GetName()}");

            if (dataFolder.Exists && (File.GetAttributes(dataFolder.FullName) & FileAttributes.Directory) != FileAttributes.Directory)
            {
                throw new InvalidPluginException($"Projected datafolder: '{dataFolder}' for {description.GetFullName()} ({file}) exists and is not a directory");
            }

            foreach (var pluginName in description.GetDepend())
            {
                if (!_loaders.TryGetValue(pluginName, out var current) || current == null)
                {
                    throw new UnknownDependencyException(pluginName);
                }
            }

            PluginClassLoader loader;

            try
            {
                loader = new PluginClassLoader(this, description, dataFolder, file);
            }
            catch (InvalidPluginException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new InvalidPluginException(ex);
            }

            _loaders.Add(description.GetName(), loader);

            return (Plugin)loader.Class;
        }

        /// <inheritdoc />
        public PluginDescriptionFile GetPluginDescription(FileInfo file)
        {
            Validate.NotNull(file, "File cannot be null");

            // Read the embedded plugin.yml straight from the PE image: no assembly loading,
            // so dependency dlls never enter the process just to check a description.
            try
            {
                using var stream = file.OpenRead();
                using var peReader = new PEReader(stream);

                if (!peReader.HasMetadata)
                    throw new InvalidDescriptionException($"{file.Name} is not a managed assembly");

                var metadata = peReader.GetMetadataReader();

                foreach (var handle in metadata.ManifestResources)
                {
                    var resource = metadata.GetManifestResource(handle);
                    var name = metadata.GetString(resource.Name);

                    if (!name.EndsWith("plugin.yml", StringComparison.OrdinalIgnoreCase))
                        continue;

                    // The compiler stores each managed resource as [u32 length][raw bytes]
                    // somewhere in the image. Locate it by searching for that record layout
                    // (resource.Offset is a table index, not a usable file offset).
                    var content = FindResourceContent(peReader, name);
                    if (content == null)
                        throw new InvalidDescriptionException($"Embedded resource '{name}' not found in {file.Name}");

                    return PluginDescriptionFile.Load(System.Text.Encoding.UTF8.GetString(content));
                }

                throw new InvalidDescriptionException($"Embedded resource 'plugin.yml' not found in {file.Name}");
            }
            catch (InvalidDescriptionException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new InvalidDescriptionException(ex);
            }
        }

        /// <summary>
        /// Locate the [u32 length][utf8 text] record for a manifest resource in the PE image.
        /// The record is accepted when its payload starts like a plugin.yml document.
        /// </summary>
        private static byte[] FindResourceContent(PEReader peReader, string resourceName)
        {
            var image = peReader.GetEntireImage();
            var bytes = image.GetContent(0, image.Length).ToArray();

            // The resource name's last segment (after the last '.') is what csc uses as the
            // record lookup key; match on the payload instead: a yml document whose first
            // line is 'name: ...'.
            for (int off = 0; off + 8 < bytes.Length; off++)
            {
                int len = BitConverter.ToInt32(bytes, off);
                if (len <= 4 || len > 1_000_000 || off + 4 + len > bytes.Length)
                    continue;

                // Payload must be plain UTF-8 text starting with a yml 'name:' key.
                if (bytes[off + 4] == 'n' && bytes[off + 5] == 'a' && bytes[off + 6] == 'm' && bytes[off + 7] == 'e' && bytes[off + 8] == ':')
                {
                    var text = System.Text.Encoding.UTF8.GetString(bytes, off + 4, len);
                    if (text.Contains("main:"))
                    {
                        var result = new byte[len];
                        Array.Copy(bytes, off + 4, result, 0, len);
                        return result;
                    }
                }
            }

            return null;
        }

        /// <inheritdoc />
        public string[] GetPluginFileFilters()
        {
            return _fileFilters.ToArray();
        }

        /// <inheritdoc />
        public List<IListener> CreateRegisteredListeners(IListener listener, IPlugin plugin)
        {
            Validate.NotNull(plugin, "Plugin can not be null");
            Validate.NotNull(listener, "IListener can not be null");

            return new List<IListener> { listener };
        }

        /// <inheritdoc />
        public void EnablePlugin(IPlugin plugin)
        {
            Validate.IsTrue(plugin is Plugin, "Plugin is not associated with this PluginLoader");
            if (plugin.IsEnabled()) return;

            plugin.GetLogger().Info($"Enabling {plugin.GetDescription().GetFullName()}");

            var csPlugin = (Plugin)(plugin);
            var pluginName = csPlugin.GetDescription().GetName();

            if (!_loaders.ContainsKey(pluginName))
            {
                _loaders.Add(pluginName, csPlugin.GetClassLoader());
            }

            try
            {
                csPlugin.SetEnabled(true);
            }
            catch (Exception e)
            {
                Handler.GetLogger().Error($"Error occurred while enabling {plugin.GetDescription().GetFullName()} (Is it up to date?)\r\n{e.Message}");
            }

            // Perhaps abort here, rather than continue going, but as it stands,
            // an abort is not possible the way it's currently written
            // TODO: Handler.GetPluginManager().CallEvent(new PluginEnableEvent(plugin));
        }

        public void DisablePlugin(IPlugin plugin)
        {
            Validate.IsTrue(plugin is Plugin, "Plugin is not associated with this PluginLoader");
            if (!plugin.IsEnabled()) return;

            var message = $"Disabling {plugin.GetDescription().GetFullName()}";
            plugin.GetLogger().Info(message);

            // TODO: Handler.GetPluginManager().CallEvent(new PluginDisableEvent(plugin));

            var jPlugin = (Plugin)plugin;
            //IClassLoader cloader = jPlugin.GetClassLoader();

            try
            {
                jPlugin.SetEnabled(false);
            }
            catch (Exception)
            {
                Handler.GetLogger().Error($"Error occurred while disabling {plugin.GetDescription().GetFullName()} (Is it up to date?)");
            }

            _loaders.Remove(jPlugin.GetDescription().GetName());

            jPlugin.GetClassLoader()?.Close();
        }
    }
}
