using System;
using System.Reflection;

namespace McpBridge
{
    /// <summary>
    /// Optional, reflection-based access to the PathFinder plugin, so McpBridge builds and runs
    /// without the PathFinder project. TryCreate returns null when PathFinder is not loaded or its
    /// shape changed; world.go_to / world.stop then fail with a clear message. The walk-completion
    /// callback stays a plain Action&lt;bool&gt; (a System type McpBridge owns), so only the Waypoint
    /// construction and the method invoke go through reflection.
    /// </summary>
    internal sealed class PathFinderBridge
    {
        private readonly object _walker;
        private readonly MethodInfo _gotoMethod;
        private readonly MethodInfo _clearMethod;
        private readonly Type _waypointType;

        /// <summary>Distance (m) within which a walk counts as already arrived.</summary>
        public float StopDistance { get; }

        private PathFinderBridge(object walker, float stopDistance, MethodInfo gotoMethod, MethodInfo clearMethod, Type waypointType)
        {
            _walker = walker;
            StopDistance = stopDistance;
            _gotoMethod = gotoMethod;
            _clearMethod = clearMethod;
            _waypointType = waypointType;
        }

        /// <summary>
        /// Wraps a live PathFinder plugin object via reflection. Returns null when the plugin or its
        /// Walker is null, or any member lookup fails (PathFinder absent, or its API drifted).
        /// </summary>
        public static PathFinderBridge TryCreate(object plugin)
        {
            if (plugin == null)
                return null;
            try
            {
                // Walker is a public field on PathFinderPlugin, not a property.
                object walker = plugin.GetType().GetField("Walker")?.GetValue(plugin)
                    ?? plugin.GetType().GetProperty("Walker")?.GetValue(plugin);
                if (walker == null)
                    return null;
                Type walkerType = walker.GetType();
                MethodInfo gotoMethod = walkerType.GetMethod("GotoUsePathfinder");
                MethodInfo clearMethod = walkerType.GetMethod("ClearWalker");
                if (gotoMethod == null || clearMethod == null)
                    return null;
                float stopDistance = Convert.ToSingle(walkerType.GetProperty("StopDistance")?.GetValue(walker));
                Type waypointType = gotoMethod.GetParameters()[0].ParameterType;
                return new PathFinderBridge(walker, stopDistance, gotoMethod, clearMethod, waypointType);
            }
            catch (Exception)
            {
                // PathFinder absent or its API drifted — the callers fail cleanly.
                return null;
            }
        }

        /// <summary>
        /// Schedules a walk to (x, y) on the shared Walker. onResult is invoked by PathFinder with the
        /// success flag when the walk finishes. Returns false when the walk could not be started
        /// (reflection failure / API drift).
        /// </summary>
        public bool Goto(float x, float y, Action<bool> onResult)
        {
            try
            {
                object waypoint = Activator.CreateInstance(_waypointType, x, y);
                _gotoMethod.Invoke(_walker, new object[] { waypoint, onResult, true });
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>Cancels the current walk and drops the current path (ClearWalker). Best effort.</summary>
        public void Clear()
        {
            try
            {
                _clearMethod.Invoke(_walker, null);
            }
            catch (Exception)
            {
                // best effort — mirrors the original void ClearWalker() call site
            }
        }
    }
}