using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEditor;
using UnityEngine;

namespace VrcfuryMaBlendshapeSync
{
    [InitializeOnLoad]
    internal static class BlendshapeSyncBridge
    {
        private const string Tag = "[VRCFury → MA BlendShape Sync]";
        private const string MaComponent = "nadena.dev.modular_avatar.core.ModularAvatarBlendshapeSync";
        private const string MaProcessor = "nadena.dev.modular_avatar.core.editor.BlendshapeSyncAnimationProcessor";
        private const string ToggleBuilder = "VF.Feature.ToggleBuilder";
        private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic |
                                             BindingFlags.Instance | BindingFlags.Static;

        private const string PackageId = "eeacks.bridge.modularfury";

        private sealed class SyncMap : Dictionary<(GameObject, string), List<Destination>> { }

        private readonly struct Destination
        {
            internal readonly SkinnedMeshRenderer Renderer;
            internal readonly string Property;
            internal readonly object Remap;

            internal Destination(SkinnedMeshRenderer renderer, string property, object remap)
            {
                Renderer = renderer;
                Property = property;
                Remap = remap;
            }
        }

        private static readonly ConditionalWeakTable<GameObject, SyncMap> Maps = new();
        private static readonly object[] NoCurveFilter = { null };
        [ThreadStatic] private static SyncMap activeToggle;

        private static FieldInfo maContext, maMappings, maRenderer, toggleObject, onMotion;
        private static PropertyInfo avatarRoot, maProperty, bindingType, bindingProperty, bindingTarget;
        private static MethodInfo mapCurve, getClips, getCurves, setCurve;
        private static ConstructorInfo wrapCurve;
        private static FieldInfo unwrapObject;
        private static bool installed;

        static BlendshapeSyncBridge()
        {
            var ma = FindType(MaComponent);
            var toggle = FindType(ToggleBuilder);
            if (ma == null || toggle == null)
            {
                var missing = ma == null && toggle == null ? "Modular Avatar and VRCFury"
                    : ma == null ? "Modular Avatar" : "VRCFury (avatar editor)";
                Debug.LogWarning($"{Tag} {missing} not detected. Bridge disabled.");
                return;
            }

            try
            {
                Install(toggle);
                installed = true;
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} Could not install the bridge. Check the installed framework versions.\n{e}");
            }
        }

        private static void Install(Type toggle)
        {
            // Bind internals once. No assembly references to the optional frameworks or SDK.
            var processor = RequireType(MaProcessor);
            var actions = RequireType("VF.Service.ActionClipService");
            var clip = RequireType("VF.Utils.Controller.VFClip");
            var motion = clip.BaseType;
            var curve = RequireType("VF.Utils.FloatOrObjectCurve");
            var binding = RequireType("VF.Utils.VFBinding");
            var iterator = RequireType("VF.Utils.AnimatorIterator+Clips");
            var loadState = Method(actions, "LoadStateAdv");
            var toggleApply = Method(toggle, "Apply", Type.EmptyTypes);

            maContext = Field(processor, "_context");
            avatarRoot = Property(maContext.FieldType, "AvatarRootObject");
            maMappings = Field(processor, "_bindingMappings");
            var summary = maMappings.FieldType.GetGenericArguments()[0];
            maRenderer = Field(summary, "Renderer");
            maProperty = Property(summary, "propertyName");
            mapCurve = Method(processor, "MapCurve");
            toggleObject = Field(toggle, "featureBaseObject");
            unwrapObject = Field(toggleObject.FieldType, "_gameObject");
            onMotion = Field(loadState.ReturnType, "onClip");
            getClips = Method(iterator, "From", new[] { motion });
            getCurves = Method(clip, "GetFloatCurves", new[] { typeof(Func<,>).MakeGenericType(binding, typeof(bool)) });
            setCurve = Method(clip, "SetCurve", new[] { typeof(UnityEngine.Object), typeof(string), curve });
            wrapCurve = curve.GetConstructor(Members, null, new[] { typeof(AnimationCurve) }, null)
                        ?? throw new MissingMethodException(curve.FullName, ".ctor(AnimationCurve)");
            bindingType = Property(binding, "type");
            bindingProperty = Property(binding, "propertyName");
            bindingTarget = Property(binding, "target");

            var harmonyType = RequireType("HarmonyLib.Harmony");
            var patch = Method(harmonyType, "Patch");
            var harmonyMethod = RequireType("HarmonyLib.HarmonyMethod");
            var harmony = Activator.CreateInstance(harmonyType, PackageId);
            var parameters = patch.GetParameters();

            void Patch(MethodBase target, string prefix = null, string postfix = null, string finalizer = null)
            {
                var args = new object[parameters.Length];
                args[0] = target;
                for (var i = 1; i < args.Length; i++)
                {
                    var hook = parameters[i].Name switch
                    {
                        "prefix" => prefix,
                        "postfix" => postfix,
                        "finalizer" => finalizer,
                        _ => null
                    };
                    if (hook != null)
                        args[i] = Activator.CreateInstance(harmonyMethod, Method(typeof(BlendshapeSyncBridge), hook));
                }
                patch.Invoke(harmony, args);
            }

            Patch(Method(processor, "OnPreprocessAvatar"), postfix: nameof(CaptureMappings));
            Patch(loadState, postfix: nameof(SyncToggleMotion));
            Patch(toggleApply, prefix: nameof(EnterToggle), finalizer: nameof(LeaveToggle));
        }

        // NDMF runs MA before Fury, and MA deletes its authoring components before Fury starts.
        // Retain MA's resolved renderer references, not paths that may change during either build.
        private static void CaptureMappings(object __instance)
        {
            if (!installed) return;
            GameObject root = null;
            try
            {
                root = (GameObject)avatarRoot.GetValue(maContext.GetValue(__instance));
                Maps.Remove(root);
                var mappings = (IDictionary)maMappings.GetValue(__instance);
                if (mappings.Count == 0) return;

                var map = new SyncMap();
                foreach (DictionaryEntry entry in mappings)
                {
                    var source = (SkinnedMeshRenderer)maRenderer.GetValue(entry.Key);
                    if (source == null) continue;
                    var targets = new List<Destination>();
                    foreach (ITuple pair in (IEnumerable)entry.Value)
                    {
                        var renderer = (SkinnedMeshRenderer)maRenderer.GetValue(pair[0]);
                        if (renderer != null)
                            targets.Add(new Destination(renderer, (string)maProperty.GetValue(pair[0]), pair[1]));
                    }
                    if (targets.Count != 0)
                        map.Add((source.gameObject, (string)maProperty.GetValue(entry.Key)), targets);
                }
                if (map.Count != 0) Maps.Add(root, map);
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} Could not capture Modular Avatar BlendShape Sync mappings.\n{e}", root);
            }
        }

        private static void EnterToggle(object __instance, out SyncMap __state)
        {
            __state = activeToggle;
            activeToggle = null;
            if (!installed) return;

            var owner = Unwrap(toggleObject.GetValue(__instance));
            for (var node = owner == null ? null : owner.transform; node != null; node = node.parent)
                if (Maps.TryGetValue(node.gameObject, out activeToggle)) break;
        }

        private static void LeaveToggle(SyncMap __state) => activeToggle = __state;

        private static void SyncToggleMotion(object __result)
        {
            var map = activeToggle;
            if (map == null) return;

            try
            {
                // LoadStateAdv has already generated the slider ramp, but Fury has not yet
                // sampled resting weights, generated resets, or optimized these clips.
                var motion = onMotion.GetValue(__result);
                var iterator = Activator.CreateInstance(getClips.ReflectedType);
                foreach (var clip in (IEnumerable)getClips.Invoke(iterator, new[] { motion }))
                {
                    // Snapshot original bindings: synced destinations do not become new sources here.
                    // Reflection requires an argument even when Fury's filter is optional.
                    foreach (ITuple pair in (Array)getCurves.Invoke(clip, NoCurveFilter))
                    {
                        var binding = pair[0];
                        if ((Type)bindingType.GetValue(binding) != typeof(SkinnedMeshRenderer)) continue;
                        var source = Unwrap(bindingTarget.GetValue(binding));
                        if (source == null || !map.TryGetValue((source, (string)bindingProperty.GetValue(binding)),
                                out var targets)) continue;

                        var curve = (AnimationCurve)pair[1];
                        if (curve.length == 0) continue;
                        foreach (var target in targets)
                        {
                            if (target.Renderer == null) continue;
                            var mapped = mapCurve.Invoke(null, new[] { curve, target.Remap });
                            setCurve.Invoke(clip, new[] { target.Renderer, target.Property, wrapCurve.Invoke(new[] { mapped }) });
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} Could not sync a VRCFury Toggle animation.\n{e}");
            }
        }

        private static GameObject Unwrap(object value) => value == null ? null : (GameObject)unwrapObject.GetValue(value);

        private static Type FindType(string name)
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                if (assembly.GetType(name, false) is Type type) return type;
            return null;
        }

        private static Type RequireType(string name) => FindType(name) ?? throw new TypeLoadException(name);

        private static FieldInfo Field(Type type, string name) =>
            type.GetField(name, Members) ?? throw new MissingFieldException(type.FullName, name);

        private static PropertyInfo Property(Type type, string name) =>
            type.GetProperty(name, Members) ?? throw new MissingMemberException(type.FullName, name);

        private static MethodInfo Method(Type type, string name, Type[] args = null) =>
            (args == null
                ? type.GetMethod(name, Members)
                : type.GetMethod(name, Members, null, args, null))
            ?? throw new MissingMethodException(type.FullName, name);
    }
}
