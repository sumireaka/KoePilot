using System;

namespace KoePilot.Windows
{
    // Persisted indices also match the order on the settings page.
    internal enum ActionSpeed { Deliberate, Balanced, Fast }

    internal static class ActionTempo
    {
        internal static bool Navigation(AgentAction action)
        {
            return action.Kind == "scroll" || action.Kind == "key" &&
                (action.Key == "pagedown" || action.Key == "pageup" || action.Key == "home" || action.Key == "end");
        }

        internal static int Glide(int normalMs, ActionSpeed speed)
        {
            if (speed == ActionSpeed.Deliberate) return normalMs * 3 / 2;
            if (speed == ActionSpeed.Fast) return Math.Max(38, normalMs * 2 / 3);
            return normalMs;
        }

        internal static int KeyInterval(ActionSpeed speed)
        {
            return speed == ActionSpeed.Deliberate ? 12 : speed == ActionSpeed.Fast ? 1 : 4;
        }
    }
}
