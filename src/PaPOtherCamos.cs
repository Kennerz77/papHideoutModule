using System;
using System.Collections.Generic;
using System.Reflection;
using EFT.InventoryLogic;

namespace PaPHideoutModule
{
    /// <summary>
    /// A 115 Infused gun that also wears a camo of Dr. K's Weapon Camos (if that mod is there): one of the two shows, never a
    /// mix. By default the camo the player chose; with the debug setting, the Pack-a-Punch look. Reached by reflection: neither
    /// mod needs the other, in any load order.
    /// </summary>
    internal static class PaPOtherCamos
    {
        private static Func<Item, bool> _wears;
        private static Action _changed;
        private static bool _looked;

        /// <summary>Whether the gun's own camo hides the Pack-a-Punch look.</summary>
        public static bool Covers(Item gun) => !PaPHideoutModulePlugin.CamoOverrides && _wears != null && Wears(gun);

        private static bool Wears(Item gun)
        {
            try
            {
                return _wears(gun);
            }
            catch (Exception e)
            {
                _wears = null;
                PaPHideoutModulePlugin.Log.LogWarning($"Weapon Camos can't be asked any more: {e.GetBaseException().Message}");
                return false;
            }
        }

        /// <summary>The setting or a gun's upgrade changed: the camo mod looks again at which guns it keeps off.</summary>
        public static void Tell()
        {
            try
            {
                _changed?.Invoke();
            }
            catch (Exception e)
            {
                PaPHideoutModulePlugin.Log.LogWarning($"Weapon Camos wasn't told: {e.GetBaseException().Message}");
            }
        }

        /// <summary>Once every plugin is loaded.</summary>
        public static void Find()
        {
            if (_looked)
                return;
            _looked = true;
            if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue("com.kennerz.weaponcamos", out BepInEx.PluginInfo info) || info.Instance == null)
                return;
            try
            {
                Type api = info.Instance.GetType().Assembly.GetType("WeaponCamos.WeaponCamoApi", true);
                const BindingFlags all = BindingFlags.Static | BindingFlags.Public;
                _wears = (Func<Item, bool>)Delegate.CreateDelegate(typeof(Func<Item, bool>), api.GetMethod("Wears", all));
                _changed = (Action)Delegate.CreateDelegate(typeof(Action), api.GetMethod("Changed", all));
                api.GetEvent("HideFor", all).AddEventHandler(null, new Func<Item, bool>(gun => PaPHideoutModulePlugin.CamoOverrides && PaPRegistry.IsInfused(gun.Id)));
                api.GetEvent("LookChanged", all).AddEventHandler(null, new Action(() => PaPHideoutModulePlugin.RefreshLooks()));
                PaPApi.InfusedChanged += Tell;
            }
            catch (Exception e)
            {
                _wears = null;
                PaPHideoutModulePlugin.Log.LogWarning($"Weapon Camos is there but too old or too new to share guns with: {e.GetBaseException().Message}");
            }
        }
    }
}
