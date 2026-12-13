using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

namespace McpBridge
{
    /// <summary>
    /// Optional, reflection-based access to the MapData plugin, so McpBridge builds and runs
    /// without the MapData project — MapData stays a soft dependency. TryCreate returns null when
    /// MapData is not loaded or its shape changed; map.view then degrades to entities + compass.
    /// </summary>
    internal sealed class MapDataBridge
    {
        /// <summary>Continent used when MapData is unavailable; mirrors MapData's own "unknown".</summary>
        public const string UnknownContinent = "unknown";

        public string Continent { get; }

        public List<Landmark> Landmarks { get; }

        public sealed record Landmark(double X, double Y, string Title, int Type, string TypeName);

        private MapDataBridge(string continent, List<Landmark> landmarks)
        {
            Continent = continent;
            Landmarks = landmarks;
        }

        /// <summary>
        /// Wraps a live MapData plugin object via reflection. Returns null when the plugin is null
        /// or any member lookup/invocation fails (MapData absent, or its API drifted) — the caller
        /// degrades instead of failing the call.
        /// </summary>
        public static MapDataBridge TryCreate(object plugin)
        {
            if (plugin == null)
                return null;
            try
            {
                Type type = plugin.GetType();
                string continent = type.GetProperty("CurrentContinent")?.GetValue(plugin) as string ?? UnknownContinent;
                var landmarks = new List<Landmark>();
                object raw = type.GetMethod("GetLandmarks")?.Invoke(plugin, new object[] { null });
                if (raw is IEnumerable items)
                {
                    foreach (object item in items)
                    {
                        if (item == null)
                            continue;
                        Type landmark = item.GetType();
                        landmarks.Add(new Landmark(
                            Convert.ToDouble(landmark.GetProperty("X")?.GetValue(item)),
                            Convert.ToDouble(landmark.GetProperty("Y")?.GetValue(item)),
                            landmark.GetProperty("Title")?.GetValue(item) as string ?? string.Empty,
                            Convert.ToInt32(landmark.GetProperty("Type")?.GetValue(item)),
                            landmark.GetProperty("TypeName")?.GetValue(item) as string ?? string.Empty));
                    }
                }
                return new MapDataBridge(continent, landmarks);
            }
            catch (Exception)
            {
                // MapData absent or its API drifted — degrade rather than fail the call.
                return null;
            }
        }
    }
}