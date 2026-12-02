// The play-mode avatar runtimes the Av3 tools drive: Av3Emulator (Lyuma.Av3Emulator.Runtime.LyumaAv3Runtime) and,
// when no Av3Emulator runtime is present, Gesture Manager (BlackStartX.GestureManager, its ModuleVrc3).
// Both are reached through reflection so the bridge compiles without either package.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using Object = UnityEngine.Object;

namespace UnityVrcMcp.Editor
{
    internal static partial class UnityVrcMcpTools
    {
        const string RuntimeTypeName = "Lyuma.Av3Emulator.Runtime.LyumaAv3Runtime";
        const string GestureManagerTypeName = "BlackStartX.GestureManager.GestureManager";

        static readonly string[] GestureNames = { "Neutral", "Fist", "HandOpen", "FingerPoint", "Victory", "RockNRoll", "HandGun", "ThumbsUp" };

        static string GestureName(object v) =>
            v != null && int.TryParse(v.ToString(), out var i) && i >= 0 && i < GestureNames.Length ? GestureNames[i] : null;

        /// <summary>Parses a gesture given as a number or a name (Fist, Victory, ...).</summary>
        static JToken GestureValue(JToken v)
        {
            if (v.Type != JTokenType.String) return v;
            var s = v.ToString();
            var i = Array.FindIndex(GestureNames, n => string.Equals(n, s, StringComparison.OrdinalIgnoreCase));
            if (i >= 0) return i;
            return int.TryParse(s, out var n2) ? n2 : throw new ArgumentException($"Unknown gesture '{s}'. Use 0-7 or {string.Join(", ", GestureNames)}.");
        }

        /// <summary>One emulated avatar, whichever emulator runs it.</summary>
        internal abstract class Emu
        {
            public abstract string Kind { get; }
            public abstract bool Alive { get; }
            public abstract GameObject Avatar { get; }
            public abstract bool IsLocal { get; }
            /// <summary>The underlying runtime object, for equality.</summary>
            public abstract object Key { get; }
            public Component Descriptor => Avatar ? Avatar.GetComponent(FindType(DescriptorType)) : null;
            public abstract List<PlayableInfo> Playables();
            /// <summary>The emulator's own parameter values (not the built-ins).</summary>
            public abstract IEnumerable<(string name, object value, string kind, bool synced)> Params();
            public abstract IEnumerable<(string name, Func<object> get)> Builtins();
            /// <summary>Sets a built-in input; null when <paramref name="name"/> isn't one.</summary>
            public abstract string SetBuiltin(string name, JToken v);
            /// <summary>Sets a parameter; returns its kind (Bool, Int, Float) or null when the avatar has no such parameter.</summary>
            public abstract string WriteParam(string name, JToken v);
            public virtual JObject Flags() => null;
            public virtual JObject Tracking() => null;
            /// <summary>Av3Emulator's LyumaAv3Runtime component (for av3_set fields), or null.</summary>
            public virtual Component Component => null;

            public override bool Equals(object obj) => obj is Emu e && Equals(e.Key, Key);
            public override int GetHashCode() => Key?.GetHashCode() ?? 0;
        }

        // ---------- finding the runtime ----------

        static Emu FindRuntime(JObject a)
        {
            if (!Application.isPlaying)
                throw new InvalidOperationException("Not in play mode. Use play_mode {state:'play'} first (Av3Emulator and Gesture Manager only run while playing).");
            var path = Str(a, "path");
            if (path != null)
                return RuntimeOn(FindGameObject(path)) ??
                       throw new ArgumentException($"Neither Av3Emulator nor Gesture Manager controls {path}. Pass the avatar's root object.");

            // Av3Emulator first; Gesture Manager when no Av3Emulator runtime is running
            var all = Av3Runtimes().Cast<Emu>().ToList();
            if (all.Count == 0) all = GmRuntimes().Cast<Emu>().ToList();
            if (all.Count == 0)
                throw new InvalidOperationException("No emulated avatar in the scene. Add Av3Emulator (Tools > Avatars 3.0 Emulator > Enable) or a Gesture Manager object, with an active avatar.");
            var local = all.Where(r => r.IsLocal).ToList();
            if (local.Count == 1) return local[0];
            if (all.Count == 1) return all[0];
            throw new ArgumentException("Several avatars are emulated; pass 'path' (the avatar): " +
                                        string.Join(" | ", (local.Count > 0 ? local : all).Select(r => GetPath(r.Avatar.transform))));
        }

        /// <summary>The runtime of an avatar (or of a runtime object), Av3Emulator first, then Gesture Manager.</summary>
        internal static Emu RuntimeOn(GameObject go)
        {
            if (!go) return null;
            var av3 = Av3RuntimeOn(go);
            if (av3) return new Av3Emu(av3);
            return GmModuleOf(go) is object module ? new GmEmu(module) : null;
        }

        // ---------- Av3Emulator ----------

        static bool IsMainRuntime(Component r) =>
            !(Get(r, "IsMirrorClone") is bool m && m) && !(Get(r, "IsShadowClone") is bool s && s) &&
            !(Get(r, "AvatarSyncSource") is Object src && src && src != r);

        static IEnumerable<Av3Emu> Av3Runtimes()
        {
            var type = FindType(RuntimeTypeName);
            return type == null
                ? Enumerable.Empty<Av3Emu>()
                : Object.FindObjectsOfType(type).Cast<Component>().Where(IsMainRuntime).Select(c => new Av3Emu(c));
        }

        /// <summary>
        /// Av3Emulator 3.5+ puts the runtime on a child object ("&lt;avatar&gt; - AVATAR EMULATOR CONTROL",
        /// RuntimeOnChildObject); older versions on the avatar root.
        /// </summary>
        static Component Av3RuntimeOn(GameObject go)
        {
            var type = FindType(RuntimeTypeName);
            if (type == null) return null;
            var own = go.GetComponent(type);
            if (own) return own;
            foreach (Transform child in go.transform)
            {
                var c = child.GetComponent(type);
                if (c && IsMainRuntime(c)) return c;
            }

            return null;
        }

        internal sealed class Av3Emu : Emu
        {
            readonly Component _rt;
            public Av3Emu(Component rt) => _rt = rt;

            public override string Kind => "Av3Emulator";
            public override bool Alive => _rt;
            public override object Key => _rt;
            public override Component Component => _rt;
            public override bool IsLocal => Get(_rt, "IsLocal") is bool l && l;

            public override GameObject Avatar
            {
                get
                {
                    if (Get(_rt, "avadesc") is Component d && d) return d.gameObject;
                    var descType = FindType(DescriptorType);
                    var parent = _rt.transform.parent;
                    if (descType != null && !_rt.GetComponent(descType) && parent && parent.GetComponent(descType)) return parent.gameObject;
                    return _rt.gameObject;
                }
            }

            public override List<PlayableInfo> Playables()
            {
                var list = (Get(_rt, "playables") as IList)?.Cast<AnimatorControllerPlayable>().ToList() ?? new List<AnimatorControllerPlayable>();
                var mixer = Get(_rt, "playableMixer") is AnimationLayerMixerPlayable mx ? mx : default;
                var names = new Dictionary<int, string>();
                foreach (var (field, label) in new[]
                         {
                             ("fxIndex", "FX"), ("actionIndex", "Action"), ("gestureIndex", "Gesture"), ("additiveIndex", "Additive"),
                             ("sittingIndex", "Sitting"), ("tposeIndex", "TPose"), ("ikposeIndex", "IKPose"),
                             ("altFXIndex", "FX (dup)"), ("altActionIndex", "Action (dup)"), ("altGestureIndex", "Gesture (dup)"), ("altAdditiveIndex", "Additive (dup)"),
                         })
                    if (Get(_rt, field) is int i && i >= 0 && !names.ContainsKey(i))
                        names[i] = label;

                var controllers = new Dictionary<string, AnimatorController>(StringComparer.OrdinalIgnoreCase);
                if (Get(_rt, "allControllers") is IDictionary dict)
                    foreach (DictionaryEntry e in dict)
                        if (e.Value is AnimatorController ac)
                            controllers[e.Key.ToString()] = ac;

                var res = new List<PlayableInfo>();
                for (var i = 0; i < list.Count; i++)
                {
                    var p = list[i];
                    if (!p.IsValid()) continue;
                    var type = names.TryGetValue(i, out var n) ? n : "Base";
                    controllers.TryGetValue(type.Replace(" (dup)", ""), out var ctrl);
                    res.Add(new PlayableInfo
                    {
                        Index = i, Type = type, Playable = p, Controller = ctrl,
                        StateNames = ctrl ? StateHashMaps(ctrl) : null,
                        Weight = mixer.IsValid() && i + 1 < mixer.GetInputCount() ? mixer.GetInputWeight(i + 1) : 1f,
                    });
                }

                return res;
            }

            public override IEnumerable<(string name, object value, string kind, bool synced)> Params()
            {
                foreach (var (list, kind) in new[] { ("Bools", "Bool"), ("Ints", "Int"), ("Floats", "Float") })
                    if (Get(_rt, list) is IEnumerable items)
                        foreach (var p in items)
                            yield return ((string)Get(p, "name"), Get(p, "value"), kind, Get(p, "synced") is bool s && s);
            }

            IEnumerable<object> BuiltinDefs() =>
                _rt.GetType().GetField("BUILTIN_PARAMETERS")?.GetValue(null) is IEnumerable set ? set.Cast<object>() : Enumerable.Empty<object>();

            public override IEnumerable<(string name, Func<object> get)> Builtins() =>
                BuiltinDefs().Select(d => ((string)Get(d, "name"), (Func<object>)(() => ((Delegate)Get(d, "valueGetter")).DynamicInvoke(_rt))));

            public override string SetBuiltin(string name, JToken v)
            {
                var def = BuiltinDefs().FirstOrDefault(d => string.Equals((string)Get(d, "name"), name, StringComparison.OrdinalIgnoreCase));
                if (def == null) return null;
                var kind = Get(def, "type")?.ToString();
                var enumType = _rt.GetType().GetField(name)?.FieldType;
                var boxed = Box(v, kind, enumType);
                if (name == "VRMode") boxed = Convert.ToInt32(boxed);
                ((Delegate)Get(def, "valueSetter")).DynamicInvoke(_rt, boxed);
                return $"{name} = {boxed} (built-in)";
            }

            /// <summary>Its list entry (lastValue cleared so the emulator pushes it again) and the playables directly.</summary>
            public override string WriteParam(string name, JToken v)
            {
                foreach (var (list, kind) in new[] { ("Bools", "Bool"), ("Ints", "Int"), ("Floats", "Float") })
                {
                    if (!(Get(_rt, list) is IList items)) continue;
                    foreach (var p in items)
                    {
                        if (!string.Equals((string)Get(p, "name"), name, StringComparison.Ordinal)) continue;
                        var boxed = Box(v, kind);
                        if (kind == "Float" && p.GetType().GetProperty("exportedValue") is PropertyInfo ev) ev.SetValue(p, boxed); // value + expressionValue
                        else p.GetType().GetField("value").SetValue(p, boxed);
                        // The emulator only pushes a value when it differs from lastValue; a write made before the
                        // playables existed would otherwise never reach them.
                        var last = p.GetType().GetField("lastValue");
                        if (last != null && (!last.FieldType.IsValueType || Nullable.GetUnderlyingType(last.FieldType) != null)) last.SetValue(p, null);
                        WritePlayables(this, name, Num(boxed));
                        return kind;
                    }
                }

                return null;
            }

            public override JObject Flags()
            {
                var flags = new JObject();
                foreach (var f in new[] { "IsMirrorClone", "LocomotionIsDisabled", "EnableAvatarOSC", "CreateNonLocalClone", "ViewMirrorReflection" })
                    if (Get(_rt, f) is bool b && b) flags[f] = true;
                return flags.Count > 0 ? flags : null;
            }

            public override JObject Tracking()
            {
                if (!(Get(_rt, "IKTrackingOutputData") is object ik)) return null;
                var tracking = new JObject();
                foreach (var f in new[] { "trackingHead", "trackingLeftHand", "trackingRightHand", "trackingHip", "trackingLeftFoot", "trackingRightFoot", "trackingLeftFingers", "trackingRightFingers", "trackingEyesAndEyelids", "trackingMouthAndJaw" })
                    tracking[f.Substring(8)] = Get(ik, f)?.ToString();
                return tracking;
            }
        }

        // ---------- Gesture Manager ----------

        /// <summary>GestureManager.ControlledAvatars: avatar -> its module, for avatars a Gesture Manager runs.</summary>
        static IDictionary GmControlled() =>
            FindType(GestureManagerTypeName)?.GetField("ControlledAvatars", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) as IDictionary;

        static bool IsGmVrc3(object module) => module != null && Get(module, "Params") is IDictionary;

        static object GmModuleOf(GameObject go)
        {
            var controlled = GmControlled();
            if (controlled == null) return null;
            if (controlled.Contains(go) && IsGmVrc3(controlled[go])) return controlled[go];
            // also accept a child of the avatar
            foreach (DictionaryEntry e in controlled)
                if (e.Key is GameObject avatar && avatar && go.transform.IsChildOf(avatar.transform) && IsGmVrc3(e.Value))
                    return e.Value;
            return null;
        }

        static IEnumerable<GmEmu> GmRuntimes()
        {
            var controlled = GmControlled();
            if (controlled == null) yield break;
            foreach (DictionaryEntry e in controlled)
                if (e.Key is GameObject avatar && avatar && IsGmVrc3(e.Value))
                    yield return new GmEmu(e.Value);
        }

        internal sealed class GmEmu : Emu
        {
            readonly object _module;
            public GmEmu(object module) => _module = module;

            public override string Kind => "Gesture Manager";
            public override object Key => _module;
            public override GameObject Avatar => Get(_module, "Avatar") as GameObject;
            public override bool IsLocal => true; // Gesture Manager runs the local avatar (clones are not in ControlledAvatars)

            public override bool Alive
            {
                get
                {
                    var avatar = Avatar;
                    var controlled = GmControlled();
                    return avatar && controlled != null && controlled.Contains(avatar) && ReferenceEquals(controlled[avatar], _module);
                }
            }

            IDictionary ParamDict => Get(_module, "Params") as IDictionary;

            /// <summary>Gesture Manager's built-in parameter names (Vrc3DefaultParams.Parameters).</summary>
            static HashSet<string> BuiltinNames()
            {
                var t = FindType("BlackStartX.GestureManager.Editor.Modules.Vrc3.Vrc3DefaultParams");
                var p = t?.GetProperty("Parameters", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) as IDictionary;
                return new HashSet<string>(p?.Keys.Cast<string>() ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
            }

            const string FloatKind = "Float";

            static string KindOf(object param) => Get(param, "Type") is AnimatorControllerParameterType t
                ? t == AnimatorControllerParameterType.Float ? FloatKind : t == AnimatorControllerParameterType.Int ? "Int" : "Bool"
                : FloatKind;

            static object ValueOf(object param)
            {
                var f = param.GetType().GetMethod("FloatValue", Type.EmptyTypes)?.Invoke(param, null) is float v ? v : 0f;
                switch (KindOf(param))
                {
                    case "Int": return (int)f;
                    case "Bool": return f != 0f;
                    default: return f;
                }
            }

            /// <summary>Vrc3Param.Set(ModuleVrc3, float, object): runs Gesture Manager's own change handlers (gesture weight, OSC, menus).</summary>
            void Set(object param, float value)
            {
                var set = param.GetType().GetMethods().FirstOrDefault(m =>
                {
                    var ps = m.GetParameters();
                    return m.Name == "Set" && ps.Length == 3 && ps[1].ParameterType == typeof(float) && ps[0].ParameterType.IsInstanceOfType(_module);
                }) ?? throw new InvalidOperationException("This Gesture Manager version has no Vrc3Param.Set(module, float, source).");
                set.Invoke(param, new[] { _module, value, null });
            }

            /// <summary>
            /// The controller Gesture Manager uses for a layer left on the SDK default (for state names):
            /// ModuleVrc3Styles.Data.ControllerOf(type), the side-effect-free part of its RequestBuiltInController.
            /// </summary>
            static AnimatorController DefaultController(object layerType)
            {
                var data = FindType("BlackStartX.GestureManager.Editor.Modules.Vrc3.ModuleVrc3Styles+Data");
                var m = data?.GetMethod("ControllerOf", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                try { return m?.Invoke(null, new[] { layerType }) as AnimatorController; }
                catch (TargetInvocationException) { return null; }
            }

            public override List<PlayableInfo> Playables()
            {
                var res = new List<PlayableInfo>();
                if (!(Get(_module, "_layers") is IDictionary layers)) return res;
                var controllers = new Dictionary<string, AnimatorController>(StringComparer.OrdinalIgnoreCase);
                var desc = Descriptor;
                foreach (var field in new[] { "baseAnimationLayers", "specialAnimationLayers" })
                    if (Get(desc, field) is IEnumerable ls)
                        foreach (var l in ls)
                            if (!(Get(l, "isDefault") is bool d && d) && Get(l, "animatorController") is AnimatorController ac)
                                controllers[Get(l, "type")?.ToString() ?? ""] = ac;

                var i = 0;
                foreach (DictionaryEntry e in layers)
                {
                    var data = e.Value;
                    if (!(Get(data, "Playable") is AnimatorControllerPlayable p) || !p.IsValid()) continue;
                    var type = e.Key.ToString();
                    if (!controllers.TryGetValue(type, out var ctrl)) ctrl = DefaultController(e.Key);
                    res.Add(new PlayableInfo
                    {
                        Index = i++, Type = type, Playable = p, Controller = ctrl,
                        StateNames = ctrl ? StateHashMaps(ctrl) : null, Weight = MixerWeight(p),
                    });
                }

                return res;
            }

            public override IEnumerable<(string name, object value, string kind, bool synced)> Params()
            {
                var builtins = BuiltinNames();
                if (!(ParamDict is IDictionary dict)) yield break;
                foreach (DictionaryEntry e in dict)
                {
                    var name = (string)e.Key;
                    if (builtins.Contains(name)) continue;
                    yield return (name, ValueOf(e.Value), KindOf(e.Value), !string.Equals(Get(e.Value, "Sync")?.ToString(), "No", StringComparison.Ordinal));
                }
            }

            public override IEnumerable<(string name, Func<object> get)> Builtins()
            {
                var dict = ParamDict;
                if (dict == null) yield break;
                foreach (var name in BuiltinNames().Where(dict.Contains).OrderBy(n => n, StringComparer.Ordinal))
                {
                    var param = dict[name];
                    yield return (name, () => ValueOf(param));
                }
            }

            public override string SetBuiltin(string name, JToken v)
            {
                var dict = ParamDict;
                var match = BuiltinNames().FirstOrDefault(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
                if (match == null || dict == null || !dict.Contains(match)) return null;
                if (match == "GestureLeft" || match == "GestureRight") v = GestureValue(v);
                var param = dict[match];
                var boxed = Box(v, KindOf(param));
                Set(param, (float)Num(boxed));
                return $"{match} = {boxed} (built-in)";
            }

            public override string WriteParam(string name, JToken v)
            {
                var dict = ParamDict;
                if (dict == null || !dict.Contains(name)) return null;
                var param = dict[name];
                var kind = KindOf(param);
                Set(param, (float)Num(Box(v, kind)));
                return kind;
            }

            public override JObject Flags() =>
                Get(_module, "LocomotionDisabled") is bool b && b ? new JObject { ["LocomotionDisabled"] = true } : null;

            public override JObject Tracking()
            {
                if (!(Get(_module, "TrackingControls") is IDictionary tc)) return null;
                var o = new JObject();
                foreach (DictionaryEntry e in tc) o[e.Key.ToString()] = e.Value?.ToString();
                return o;
            }
        }

        /// <summary>The weight of a playable's input on the layer mixer it feeds.</summary>
        static float MixerWeight(Playable p)
        {
            if (p.GetOutputCount() == 0) return 1f;
            var mixer = p.GetOutput(0);
            if (!mixer.IsValid()) return 1f;
            for (var i = 0; i < mixer.GetInputCount(); i++)
                if (mixer.GetInput(i).Equals(p))
                    return mixer.GetInputWeight(i);
            return 1f;
        }

        static float MixerWeight(AnimatorControllerPlayable p) => MixerWeight((Playable)p);
    }
}
