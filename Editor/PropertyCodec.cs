using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Jamroom
{
    /// <summary>
    /// Turns the serialized state of any object, including components from third-party plugins, into
    /// property path / text pairs and back. Working per property lets two people edit the same component.
    /// </summary>
    static class PropertyCodec
    {
        const int MaxProperties = 20000;

        [Serializable] sealed class Box { public AnimationCurve c; public Gradient g; }

        /// <summary>Object bookkeeping that is synced through structure messages, or is local to one editor.</summary>
        static readonly HashSet<string> Skip = new HashSet<string>
        {
            "m_ObjectHideFlags", "m_CorrespondingSourceObject", "m_PrefabInstance", "m_PrefabAsset", "m_GameObject", "m_Father",
            "m_Children", "m_Script", "m_EditorHideFlags", "m_RootOrder", "m_Component", "m_EditorClassIdentifier", "m_PrefabParentObject",
            "m_PrefabInternal", "serializedVersion"
        };

        /// <summary>Reads all properties, or null when there are too many to send live.</summary>
        public static JObj Read(Object target, Func<Object, string> encodeSceneObject)
        {
            var result = new JObj();
            using (var so = new SerializedObject(target))
            {
                var p = so.GetIterator();
                var enter = true;
                while (p.Next(enter))
                {
                    enter = false;
                    if (p.depth == 0 && Skip.Contains(p.name)) continue;
                    if (p.propertyType == SerializedPropertyType.Generic) { enter = true; continue; }
                    if (p.propertyType == SerializedPropertyType.ManagedReference) enter = true;
                    var value = Encode(p, encodeSceneObject);
                    if (value != null) result[p.propertyPath] = value;
                    if (result.Count > MaxProperties) return null;
                }
            }
            return result;
        }

        /// <summary>Writes properties without touching the undo history. Returns those whose references are not here yet.</summary>
        public static JObj Write(Object target, JObj values, Func<Object, string> encodeSceneObject, Func<string, Object> findSceneObject)
        {
            var unresolved = new JObj();
            // Shorter paths first: array sizes and managed reference types come before the elements inside them.
            var paths = new List<string>(values.Keys);
            paths.Sort((a, b) => a.Length != b.Length ? a.Length.CompareTo(b.Length) : string.CompareOrdinal(a, b));
            using (var so = new SerializedObject(target))
            {
                foreach (var path in paths)
                {
                    var dot = path.IndexOf('.');
                    if (Skip.Contains(dot < 0 ? path : path.Substring(0, dot))) continue;
                    var text = values.Str(path, null);
                    var p = so.FindProperty(path);
                    if (p == null || text == null || Encode(p, encodeSceneObject) == text) continue;
                    try
                    {
                        if (!Decode(p, text, findSceneObject)) unresolved[path] = text;
                    }
                    catch (FormatException) { }
                    catch (IndexOutOfRangeException) { }
                    catch (OverflowException) { }
                }
                so.ApplyModifiedPropertiesWithoutUndo();
            }
            return unresolved;
        }

        static string Join(params float[] v)
        {
            var parts = new string[v.Length];
            for (var i = 0; i < v.Length; i++) parts[i] = v[i].ToString("R", CultureInfo.InvariantCulture);
            return string.Join(",", parts);
        }

        static string Join(params int[] v) => string.Join(",", v);

        static string Encode(SerializedProperty p, Func<Object, string> encodeSceneObject)
        {
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer: return p.longValue.ToString(CultureInfo.InvariantCulture);
                case SerializedPropertyType.Boolean: return p.boolValue ? "1" : "0";
                case SerializedPropertyType.Float:
                    return p.numericType == SerializedPropertyNumericType.Double
                        ? p.doubleValue.ToString("R", CultureInfo.InvariantCulture)
                        : p.floatValue.ToString("R", CultureInfo.InvariantCulture);
                case SerializedPropertyType.String: return p.stringValue;
                case SerializedPropertyType.LayerMask:
                case SerializedPropertyType.Enum:
                case SerializedPropertyType.Character:
                case SerializedPropertyType.ArraySize: return p.intValue.ToString(CultureInfo.InvariantCulture);
#if UNITY_6000_0_OR_NEWER
                case SerializedPropertyType.RenderingLayerMask: return p.uintValue.ToString(CultureInfo.InvariantCulture);
#endif
                case SerializedPropertyType.Color: { var c = p.colorValue; return Join(c.r, c.g, c.b, c.a); }
                case SerializedPropertyType.Vector2: { var v = p.vector2Value; return Join(v.x, v.y); }
                case SerializedPropertyType.Vector3: { var v = p.vector3Value; return Join(v.x, v.y, v.z); }
                case SerializedPropertyType.Vector4: { var v = p.vector4Value; return Join(v.x, v.y, v.z, v.w); }
                case SerializedPropertyType.Quaternion: { var v = p.quaternionValue; return Join(v.x, v.y, v.z, v.w); }
                case SerializedPropertyType.Rect: { var r = p.rectValue; return Join(r.x, r.y, r.width, r.height); }
                case SerializedPropertyType.Bounds: { Vector3 c = p.boundsValue.center, s = p.boundsValue.size; return Join(c.x, c.y, c.z, s.x, s.y, s.z); }
                case SerializedPropertyType.Vector2Int: { var v = p.vector2IntValue; return Join(v.x, v.y); }
                case SerializedPropertyType.Vector3Int: { var v = p.vector3IntValue; return Join(v.x, v.y, v.z); }
                case SerializedPropertyType.RectInt: { var r = p.rectIntValue; return Join(r.x, r.y, r.width, r.height); }
                case SerializedPropertyType.BoundsInt: { Vector3Int c = p.boundsIntValue.position, s = p.boundsIntValue.size; return Join(c.x, c.y, c.z, s.x, s.y, s.z); }
                case SerializedPropertyType.Hash128: return p.hash128Value.ToString();
                case SerializedPropertyType.AnimationCurve: return JsonUtility.ToJson(new Box { c = p.animationCurveValue });
                case SerializedPropertyType.Gradient: return JsonUtility.ToJson(new Box { g = p.gradientValue });
                case SerializedPropertyType.ManagedReference: return p.managedReferenceFullTypename;
                case SerializedPropertyType.ObjectReference: return EncodeReference(p.objectReferenceValue, encodeSceneObject);
                case SerializedPropertyType.ExposedReference: return EncodeReference(p.exposedReferenceValue, encodeSceneObject);
                default: return null;
            }
        }

        /// <summary>Null means "cannot be expressed", such as a mesh that only exists in this editor's memory.</summary>
        static string EncodeReference(Object o, Func<Object, string> encodeSceneObject)
        {
            if (ReferenceEquals(o, null)) return "";
            if (o == null) return null;
            if (EditorUtility.IsPersistent(o)) return "a:" + GlobalObjectId.GetGlobalObjectIdSlow(o);
            var id = encodeSceneObject(o);
            return id == null ? null : "s:" + id;
        }

        static float[] Floats(string text) => Array.ConvertAll(text.Split(','), s => float.Parse(s, CultureInfo.InvariantCulture));
        static int[] Ints(string text) => Array.ConvertAll(text.Split(','), s => int.Parse(s, CultureInfo.InvariantCulture));

        static bool Decode(SerializedProperty p, string text, Func<string, Object> findSceneObject)
        {
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer: p.longValue = long.Parse(text, CultureInfo.InvariantCulture); break;
                case SerializedPropertyType.Boolean: p.boolValue = text == "1"; break;
                case SerializedPropertyType.Float:
                    if (p.numericType == SerializedPropertyNumericType.Double) p.doubleValue = double.Parse(text, CultureInfo.InvariantCulture);
                    else p.floatValue = float.Parse(text, CultureInfo.InvariantCulture);
                    break;
                case SerializedPropertyType.String: p.stringValue = text; break;
                case SerializedPropertyType.LayerMask:
                case SerializedPropertyType.Enum:
                case SerializedPropertyType.Character:
                case SerializedPropertyType.ArraySize: p.intValue = int.Parse(text, CultureInfo.InvariantCulture); break;
#if UNITY_6000_0_OR_NEWER
                case SerializedPropertyType.RenderingLayerMask: p.uintValue = uint.Parse(text, CultureInfo.InvariantCulture); break;
#endif
                case SerializedPropertyType.Color: { var f = Floats(text); p.colorValue = new Color(f[0], f[1], f[2], f[3]); break; }
                case SerializedPropertyType.Vector2: { var f = Floats(text); p.vector2Value = new Vector2(f[0], f[1]); break; }
                case SerializedPropertyType.Vector3: { var f = Floats(text); p.vector3Value = new Vector3(f[0], f[1], f[2]); break; }
                case SerializedPropertyType.Vector4: { var f = Floats(text); p.vector4Value = new Vector4(f[0], f[1], f[2], f[3]); break; }
                case SerializedPropertyType.Quaternion: { var f = Floats(text); p.quaternionValue = new Quaternion(f[0], f[1], f[2], f[3]); break; }
                case SerializedPropertyType.Rect: { var f = Floats(text); p.rectValue = new Rect(f[0], f[1], f[2], f[3]); break; }
                case SerializedPropertyType.Bounds: { var f = Floats(text); p.boundsValue = new Bounds(new Vector3(f[0], f[1], f[2]), new Vector3(f[3], f[4], f[5])); break; }
                case SerializedPropertyType.Vector2Int: { var i = Ints(text); p.vector2IntValue = new Vector2Int(i[0], i[1]); break; }
                case SerializedPropertyType.Vector3Int: { var i = Ints(text); p.vector3IntValue = new Vector3Int(i[0], i[1], i[2]); break; }
                case SerializedPropertyType.RectInt: { var i = Ints(text); p.rectIntValue = new RectInt(i[0], i[1], i[2], i[3]); break; }
                case SerializedPropertyType.BoundsInt: { var i = Ints(text); p.boundsIntValue = new BoundsInt(i[0], i[1], i[2], i[3], i[4], i[5]); break; }
                case SerializedPropertyType.Hash128: p.hash128Value = Hash128.Parse(text); break;
                case SerializedPropertyType.AnimationCurve: p.animationCurveValue = JsonUtility.FromJson<Box>(text).c; break;
                case SerializedPropertyType.Gradient: p.gradientValue = JsonUtility.FromJson<Box>(text).g; break;
                case SerializedPropertyType.ManagedReference:
                {
                    if (text == "") { p.managedReferenceValue = null; break; }
                    var space = text.IndexOf(' ');
                    if (space < 0) return true;
                    var type = Types.Find(text.Substring(space + 1).Replace('/', '+') + ", " + text.Substring(0, space));
                    if (type == null) return false;
                    // Only types Unity itself could have stored in this field, never an arbitrary class.
                    if (!type.IsSerializable || typeof(Object).IsAssignableFrom(type) || type.IsAbstract) return true;
                    p.managedReferenceValue = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(type);
                    break;
                }
                case SerializedPropertyType.ObjectReference:
                {
                    if (!FindReference(text, findSceneObject, out var o)) return false;
                    p.objectReferenceValue = o;
                    break;
                }
                case SerializedPropertyType.ExposedReference:
                {
                    if (!FindReference(text, findSceneObject, out var o)) return false;
                    p.exposedReferenceValue = o;
                    break;
                }
            }
            return true;
        }

        static bool FindReference(string text, Func<string, Object> findSceneObject, out Object found)
        {
            found = null;
            if (text == "") return true;
            if (text.StartsWith("s:", StringComparison.Ordinal)) found = findSceneObject(text.Substring(2));
            else if (text.StartsWith("a:", StringComparison.Ordinal) && GlobalObjectId.TryParse(text.Substring(2), out var id))
                found = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(id);
            return found != null;
        }
    }

    static class Types
    {
        static readonly Dictionary<string, Type> Cache = new Dictionary<string, Type>();

        public static string Name(Type t) => t.FullName + ", " + t.Assembly.GetName().Name;

        public static Type Find(string name)
        {
            if (Cache.TryGetValue(name, out var t)) return t;
            var comma = name.LastIndexOf(", ", StringComparison.Ordinal);
            if (comma < 0) return null;
            string full = name.Substring(0, comma), assembly = name.Substring(comma + 2);
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (a.GetName().Name != assembly) continue;
                t = a.GetType(full);
                if (t != null) return Cache[name] = t;
            }
            return null;
        }
    }
}
