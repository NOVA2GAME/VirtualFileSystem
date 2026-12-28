using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Nova.VFS.Editor
{
    /// <summary>
    /// VFSAssetReference / VFSAssetReference&lt;T&gt; / VFSSceneReference / VFSRawReference 的自定义 Inspector 绘制器：
    /// - 仿原生 EditorGUI.ObjectField 外观，支持拖拽主资产与子资产（Sprite/AnimationClip/Mesh 等），并在右侧 Picker 圆点处以淡绿色底色与原生强引用区分
    /// - 点击右侧 Picker 按钮弹出 VFS 专属目录树选择窗（自动按类型过滤）
    /// - 数组/List 元素省略无意义的 GUID 左侧标签，框体铺满整行
    /// - 正确处理多选混合态（showMixedValue）
    /// - 严格区分「原资产已丢失（Missing Asset）」与「尚未加入 VFS（Not in VFS + 弹出已有虚拟磁盘菜单插入/升级）」
    /// - 不显示 VFS 逻辑路径，尊重同一资产允许在 VFS 多处配置的语义
    /// </summary>
    [CustomPropertyDrawer(typeof(VFSAssetReference), true)]
    public sealed class VFSAssetReferenceDrawer : PropertyDrawer
    {
        private const float PickerButtonWidth = 18f;
        private static readonly Color PickerBadgeDarkOverlay = new Color(0.24f, 0.80f, 0.45f, 0.28f);
        private static readonly Color PickerBadgeLightOverlay = new Color(0.18f, 0.72f, 0.36f, 0.24f);
        private static readonly Color PickerDividerDark = new Color(0.24f, 0.80f, 0.45f, 0.45f);
        private static readonly Color PickerDividerLight = new Color(0.16f, 0.60f, 0.32f, 0.38f);
        private static GUIStyle objectFieldBoxStyle;
        private static GUIStyle pickerButtonStyle;

        private enum ReferenceVisualState
        {
            Empty,
            Mixed,
            ValidInVfs,
            MissingAsset,
            NotInVfs
        }

        public override float GetPropertyHeight(SerializedProperty property, GUIContent label)
        {
            float line = EditorGUIUtility.singleLineHeight;
            ResolveFieldConstraint(out _, out VFSReferenceFilterKind filterKind, out _);
            ReferenceVisualState state = EvaluateVisualState(property, filterKind, out _, out _, out _);
            if (state == ReferenceVisualState.MissingAsset || state == ReferenceVisualState.NotInVfs)
                return line * 2f + 4f;

            return line;
        }

        public override void OnGUI(Rect position, SerializedProperty property, GUIContent label)
        {
            SerializedProperty guidProp = property.FindPropertyRelative("guid");
            SerializedProperty subProp = property.FindPropertyRelative("subAssetName");
            if (guidProp == null)
            {
                EditorGUI.LabelField(position, label.text, "Invalid VFSAssetReference");
                return;
            }

            ResolveFieldConstraint(out Type expectedType, out VFSReferenceFilterKind filterKind, out string typeLabel);
            ReferenceVisualState state = EvaluateVisualState(property, filterKind, out string guid, out string subAssetName, out string assetPath);

            float line = EditorGUIUtility.singleLineHeight;
            var firstLineRect = new Rect(position.x, position.y, position.width, line);
            bool isArrayElement = IsArrayElementProperty(property);

            EditorGUI.BeginProperty(position, isArrayElement ? GUIContent.none : label, property);

            int controlId = GUIUtility.GetControlID(FocusType.Keyboard, firstLineRect);
            Rect valueRect = isArrayElement
                ? EditorGUI.IndentedRect(firstLineRect)
                : EditorGUI.PrefixLabel(firstLineRect, controlId, label);
            Rect pickerRect = new Rect(valueRect.xMax - PickerButtonWidth - 1f, valueRect.y + 1f, PickerButtonWidth, valueRect.height - 2f);
            Rect boxClickRect = new Rect(valueRect.x, valueRect.y, Mathf.Max(20f, valueRect.width - PickerButtonWidth - 1f), valueRect.height);

            UnityEngine.Object resolvedObj = state == ReferenceVisualState.ValidInVfs || state == ReferenceVisualState.NotInVfs
                ? ResolveReferencedObject(assetPath, expectedType, subAssetName)
                : null;

            HandleDragAndDrop(valueRect, property, guidProp, subProp, expectedType, filterKind);
            HandleFieldEvents(boxClickRect, controlId, guidProp, subProp, resolvedObj, state, guid, subAssetName, filterKind);

            // 1. 绘制仿原生 ObjectField 主体框（覆盖完整 valueRect，右侧为内嵌圆圈预留内边距）
            DrawObjectFieldBox(valueRect, controlId, state, resolvedObj, assetPath, guid, subAssetName, typeLabel);

            // 2. 绘制内嵌圆圈 Picker 按钮，并后绘淡绿色半透明叠加层（原生 ObjectFieldButton 贴图不透明，后绘才能与原生强引用区分）
            bool pickerClicked = GUI.Button(pickerRect, GUIContent.none, GetPickerButtonStyle());
            DrawPickerBadgeOverlay(pickerRect);
            if (pickerClicked)
            {
                SerializedObject targetSo = property.serializedObject;
                string propPath = property.propertyPath;
                PopupWindow.Show(
                    valueRect,
                    new VFSAssetPickerWindow(
                        expectedType,
                        filterKind,
                        state == ReferenceVisualState.Mixed ? string.Empty : guid,
                        state == ReferenceVisualState.Mixed ? string.Empty : subAssetName,
                        (selectedGuid, selectedSubName) =>
                        {
                            if (targetSo == null || targetSo.targetObject == null)
                                return;

                            targetSo.Update();
                            SerializedProperty targetProp = targetSo.FindProperty(propPath);
                            if (targetProp != null)
                            {
                                SerializedProperty g = targetProp.FindPropertyRelative("guid");
                                SerializedProperty s = targetProp.FindPropertyRelative("subAssetName");
                                if (g != null)
                                    g.stringValue = selectedGuid ?? string.Empty;
                                if (s != null)
                                    s.stringValue = selectedSubName ?? string.Empty;
                                targetSo.ApplyModifiedProperties();
                            }
                        }));
            }

            // 3. 异常状态第二行（区分 Missing Asset 与 Not in VFS）
            if (state == ReferenceVisualState.MissingAsset || state == ReferenceVisualState.NotInVfs)
            {
                var statusRect = new Rect(valueRect.x, position.y + line + 2f, valueRect.width, line);
                DrawStatusActionRow(statusRect, state, filterKind, assetPath, guid, guidProp, subProp);
            }

            EditorGUI.EndProperty();
        }

        private ReferenceVisualState EvaluateVisualState(
            SerializedProperty property,
            VFSReferenceFilterKind filterKind,
            out string guid,
            out string subAssetName,
            out string assetPath)
        {
            guid = string.Empty;
            subAssetName = string.Empty;
            assetPath = string.Empty;

            SerializedProperty guidProp = property.FindPropertyRelative("guid");
            SerializedProperty subProp = property.FindPropertyRelative("subAssetName");
            if (guidProp == null)
                return ReferenceVisualState.Empty;

            if (guidProp.hasMultipleDifferentValues || (subProp != null && subProp.hasMultipleDifferentValues))
                return ReferenceVisualState.Mixed;

            guid = guidProp.stringValue ?? string.Empty;
            subAssetName = subProp != null ? (subProp.stringValue ?? string.Empty) : string.Empty;
            if (string.IsNullOrEmpty(guid))
                return ReferenceVisualState.Empty;

            assetPath = AssetDatabase.GUIDToAssetPath(guid);
            if (string.IsNullOrEmpty(assetPath) || AssetDatabase.IsValidFolder(assetPath) || !AssetFileExists(assetPath))
                return ReferenceVisualState.MissingAsset;

            bool inVfs;
            switch (filterKind)
            {
                case VFSReferenceFilterKind.RawFile:
                    inVfs = VFSDiskStore.HasRawGuid(guid);
                    break;
                case VFSReferenceFilterKind.Scene:
                    inVfs = VFSDiskStore.HasSceneGuid(guid);
                    break;
                case VFSReferenceFilterKind.Asset:
                    inVfs = VFSDiskStore.HasUnityAssetGuid(guid);
                    break;
                default:
                    inVfs = VFSDiskStore.HasGuid(guid);
                    break;
            }

            return inVfs
                ? ReferenceVisualState.ValidInVfs
                : ReferenceVisualState.NotInVfs;
        }

        private static void DrawObjectFieldBox(
            Rect fieldRect,
            int controlId,
            ReferenceVisualState state,
            UnityEngine.Object resolvedObj,
            string assetPath,
            string guid,
            string subAssetName,
            string typeLabel)
        {
            if (Event.current.type != EventType.Repaint)
                return;

            GUIContent content;
            Color prevColor = GUI.color;

            switch (state)
            {
                case ReferenceVisualState.Mixed:
                    content = new GUIContent("—");
                    break;
                case ReferenceVisualState.Empty:
                    content = new GUIContent($"None ({typeLabel})");
                    break;
                case ReferenceVisualState.MissingAsset:
                {
                    string shortGuid = guid.Length > 8 ? guid.Substring(0, 8) : guid;
                    content = new GUIContent($"Missing ({shortGuid}...)");
                    GUI.color = new Color(1f, 0.45f, 0.45f);
                    break;
                }
                default:
                {
                    string mainName = Path.GetFileNameWithoutExtension(assetPath);
                    string displayText;
                    if (!string.IsNullOrEmpty(subAssetName) &&
                        !string.Equals(subAssetName, mainName, StringComparison.OrdinalIgnoreCase))
                    {
                        displayText = $"{mainName} [{subAssetName}]";
                    }
                    else if (!string.IsNullOrEmpty(subAssetName))
                    {
                        displayText = subAssetName;
                    }
                    else
                    {
                        displayText = resolvedObj != null ? resolvedObj.name : mainName;
                    }

                    Texture icon = resolvedObj != null
                        ? (AssetPreview.GetMiniThumbnail(resolvedObj) ?? AssetDatabase.GetCachedIcon(assetPath))
                        : AssetDatabase.GetCachedIcon(assetPath);

                    content = new GUIContent(displayText, icon);
                    break;
                }
            }

            GetObjectFieldBoxStyle().Draw(fieldRect, content, controlId, false, fieldRect.Contains(Event.current.mousePosition));
            GUI.color = prevColor;
        }

        private static bool IsArrayElementProperty(SerializedProperty property)
        {
            string path = property?.propertyPath;
            return !string.IsNullOrEmpty(path) &&
                   path[path.Length - 1] == ']' &&
                   path.IndexOf(".Array.data[", StringComparison.Ordinal) >= 0;
        }

        private static void DrawPickerBadgeOverlay(Rect pickerRect)
        {
            if (Event.current.type != EventType.Repaint)
                return;

            Color badgeOverlay = EditorGUIUtility.isProSkin ? PickerBadgeDarkOverlay : PickerBadgeLightOverlay;
            Color divider = EditorGUIUtility.isProSkin ? PickerDividerDark : PickerDividerLight;
            EditorGUI.DrawRect(pickerRect, badgeOverlay);
            EditorGUI.DrawRect(new Rect(pickerRect.x, pickerRect.y, 1f, pickerRect.height), divider);
        }

        private static void DrawStatusActionRow(
            Rect rowRect,
            ReferenceVisualState state,
            VFSReferenceFilterKind filterKind,
            string assetPath,
            string guid,
            SerializedProperty guidProp,
            SerializedProperty subProp)
        {
            if (state == ReferenceVisualState.MissingAsset)
            {
                const float clearBtnW = 54f;
                var textRect = new Rect(rowRect.x, rowRect.y, Mathf.Max(40f, rowRect.width - clearBtnW - 4f), rowRect.height);
                var btnRect = new Rect(textRect.xMax + 4f, rowRect.y, clearBtnW, rowRect.height);

                Color prev = GUI.color;
                GUI.color = new Color(1f, 0.35f, 0.35f);
                EditorGUI.LabelField(textRect, "原资产已丢失 (Missing Asset)", EditorStyles.miniBoldLabel);
                GUI.color = prev;

                if (GUI.Button(btnRect, "Clear", EditorStyles.miniButton))
                {
                    guidProp.stringValue = string.Empty;
                    if (subProp != null)
                        subProp.stringValue = string.Empty;
                }
                return;
            }

            // NotInVfs：点击弹出当前已有虚拟磁盘列表进行插入添加或模式升级
            bool isRawTarget = filterKind == VFSReferenceFilterKind.RawFile;
            const float addBtnW = 102f;
            var warnRect = new Rect(rowRect.x, rowRect.y, Mathf.Max(40f, rowRect.width - addBtnW - 4f), rowRect.height);
            var addBtnRect = new Rect(warnRect.xMax + 4f, rowRect.y, addBtnW, rowRect.height);

            Color prevColor = GUI.color;
            GUI.color = new Color(1f, 0.65f, 0.25f);
            EditorGUI.LabelField(warnRect, isRawTarget ? "尚未以 Raw 加入 VFS" : "尚未加入 VFS 目录树", EditorStyles.miniBoldLabel);
            GUI.color = prevColor;

            string btnText = isRawTarget ? "Raw加入磁盘" : "加入磁盘";
            if (EditorGUI.DropdownButton(addBtnRect, new GUIContent(btnText), FocusType.Passive, EditorStyles.miniPullDown))
                ShowAddToDiskMenu(addBtnRect, assetPath, guid, isRawTarget ? VFSRawMode.RawOnly : (VFSRawMode?)null);
        }

        private static void ShowAddToDiskMenu(Rect buttonRect, string assetPath, string guid, VFSRawMode? requestedRawMode)
        {
            List<VFSTreeNode> disks = VFSDiskStore.GetDisks();
            var menu = new GenericMenu();

            if (disks.Count == 0)
            {
                menu.AddDisabledItem(new GUIContent("暂无虚拟磁盘"));
                menu.AddSeparator("");
                menu.AddItem(new GUIContent("打开 VFS 虚拟文件系统..."), false, VFSBrowser.OpenWindow);
            }
            else
            {
                for (int i = 0; i < disks.Count; i++)
                {
                    VFSTreeNode disk = disks[i];
                    string diskName = disk.Name;
                    string safeLabel = diskName.Replace('/', '_');
                    bool willUpgrade = VFSDiskStore.WillUpgradeExistingAssetInDisk(disk, guid, requestedRawMode);
                    string itemText = willUpgrade ? $"{safeLabel} (升级为 Asset+Raw)" : safeLabel;

                    menu.AddItem(
                        new GUIContent(itemText),
                        false,
                        () => VFSDiskStore.AddAssetToDisk(diskName, assetPath, requestedRawMode));
                }
            }

            menu.DropDown(buttonRect);
        }

        private static void HandleFieldEvents(
            Rect fieldRect,
            int controlId,
            SerializedProperty guidProp,
            SerializedProperty subProp,
            UnityEngine.Object resolvedObj,
            ReferenceVisualState state,
            string guid,
            string subAssetName,
            VFSReferenceFilterKind filterKind)
        {
            Event evt = Event.current;
            if (evt == null)
                return;

            if (evt.type == EventType.MouseDown && evt.button == 0 && fieldRect.Contains(evt.mousePosition))
            {
                GUIUtility.keyboardControl = controlId;
                if (state != ReferenceVisualState.Mixed)
                {
                    if (resolvedObj != null)
                        EditorGUIUtility.PingObject(resolvedObj);
                    if (state == ReferenceVisualState.ValidInVfs && !string.IsNullOrEmpty(guid))
                        VFSBrowser.PingAssetByGuid(guid, subAssetName, filterKind);
                }
                evt.Use();
                return;
            }

            if (evt.type == EventType.KeyDown &&
                GUIUtility.keyboardControl == controlId &&
                (evt.keyCode == KeyCode.Delete || evt.keyCode == KeyCode.Backspace))
            {
                guidProp.stringValue = string.Empty;
                if (subProp != null)
                    subProp.stringValue = string.Empty;
                evt.Use();
            }
        }

        private static void HandleDragAndDrop(
            Rect dropRect,
            SerializedProperty property,
            SerializedProperty guidProp,
            SerializedProperty subProp,
            Type expectedType,
            VFSReferenceFilterKind filterKind)
        {
            Event evt = Event.current;
            if (evt == null || !dropRect.Contains(evt.mousePosition))
                return;

            if (evt.type != EventType.DragUpdated && evt.type != EventType.DragPerform)
                return;

            if (!TryExtractValidDraggedAsset(expectedType, filterKind, out string draggedGuid, out string draggedSubName))
            {
                DragAndDrop.visualMode = DragAndDropVisualMode.Rejected;
                evt.Use();
                return;
            }

            DragAndDrop.visualMode = DragAndDropVisualMode.Copy;
            if (evt.type == EventType.DragPerform)
            {
                DragAndDrop.AcceptDrag();
                guidProp.stringValue = draggedGuid;
                if (subProp != null)
                    subProp.stringValue = draggedSubName;
                property.serializedObject.ApplyModifiedProperties();
            }
            evt.Use();
        }

        private static bool TryExtractValidDraggedAsset(
            Type expectedType,
            VFSReferenceFilterKind filterKind,
            out string guid,
            out string subAssetName)
        {
            guid = string.Empty;
            subAssetName = string.Empty;

            UnityEngine.Object[] refs = DragAndDrop.objectReferences;
            if (refs == null || refs.Length == 0 || refs[0] == null)
                return false;

            UnityEngine.Object candidate = refs[0];
            string assetPath = AssetDatabase.GetAssetPath(candidate);
            if (string.IsNullOrEmpty(assetPath) || AssetDatabase.IsValidFolder(assetPath))
                return false;

            if (filterKind == VFSReferenceFilterKind.Scene)
            {
                if (!assetPath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                    return false;

                guid = AssetDatabase.AssetPathToGUID(assetPath);
                return !string.IsNullOrEmpty(guid);
            }

            if (filterKind == VFSReferenceFilterKind.RawFile)
            {
                if (assetPath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                    return false;

                guid = AssetDatabase.AssetPathToGUID(assetPath);
                return !string.IsNullOrEmpty(guid);
            }

            if (filterKind == VFSReferenceFilterKind.Asset &&
                (assetPath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) ||
                 VFSDiskStore.IsAutoRawAsset(assetPath)))
            {
                return false;
            }

            // 兼容拖拽 Prefab 匹配组件类型（如 VFSAssetReference<Button>）
            if (typeof(Component).IsAssignableFrom(expectedType) && candidate is GameObject go)
            {
                if (go.GetComponent(expectedType) == null)
                    return false;

                guid = AssetDatabase.AssetPathToGUID(assetPath);
                return !string.IsNullOrEmpty(guid);
            }

            // 兼容拖拽 Texture2D 到 VFSAssetReference<Sprite>（仅当该贴图确有 Sprite 表示时取首个）
            if (expectedType == typeof(Sprite) && candidate is Texture2D)
            {
                Sprite sprite = AssetDatabase.LoadAssetAtPath<Sprite>(assetPath);
                if (sprite == null)
                    return false;

                guid = AssetDatabase.AssetPathToGUID(assetPath);
                subAssetName = sprite.name;
                return !string.IsNullOrEmpty(guid);
            }

            if (!expectedType.IsInstanceOfType(candidate))
                return false;

            guid = AssetDatabase.AssetPathToGUID(assetPath);
            if (string.IsNullOrEmpty(guid))
                return false;

            subAssetName = AssetDatabase.IsMainAsset(candidate) ? string.Empty : candidate.name;
            return true;
        }

        private static UnityEngine.Object ResolveReferencedObject(string assetPath, Type expectedType, string subAssetName)
        {
            if (string.IsNullOrEmpty(assetPath))
                return null;

            if (!string.IsNullOrEmpty(subAssetName))
            {
                UnityEngine.Object[] all = AssetDatabase.LoadAllAssetsAtPath(assetPath);
                if (all != null)
                {
                    for (int i = 0; i < all.Length; i++)
                    {
                        if (all[i] != null &&
                            expectedType.IsInstanceOfType(all[i]) &&
                            string.Equals(all[i].name, subAssetName, StringComparison.Ordinal))
                        {
                            return all[i];
                        }
                    }
                }
            }

            return AssetDatabase.LoadAssetAtPath(assetPath, expectedType) ?? AssetDatabase.LoadMainAssetAtPath(assetPath);
        }

        private static bool AssetFileExists(string unityAssetPath)
        {
            string fullPath = Path.Combine(VFSEditorPaths.ProjectRootPath, unityAssetPath);
            return File.Exists(fullPath);
        }

        private void ResolveFieldConstraint(out Type expectedType, out VFSReferenceFilterKind filterKind, out string typeLabel)
        {
            Type fieldType = fieldInfo?.FieldType;
            if (fieldType != null)
            {
                if (fieldType.IsArray)
                    fieldType = fieldType.GetElementType();
                else if (fieldType.IsGenericType && fieldType.GetGenericTypeDefinition() == typeof(System.Collections.Generic.List<>))
                    fieldType = fieldType.GetGenericArguments()[0];
            }

            if (fieldType == typeof(VFSSceneReference))
            {
                expectedType = typeof(SceneAsset);
                filterKind = VFSReferenceFilterKind.Scene;
                typeLabel = "Scene";
                return;
            }

            if (fieldType == typeof(VFSRawReference))
            {
                expectedType = typeof(UnityEngine.Object);
                filterKind = VFSReferenceFilterKind.RawFile;
                typeLabel = "RawFile";
                return;
            }

            Type t = fieldType;
            while (t != null)
            {
                if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(VFSAssetReference<>))
                {
                    expectedType = t.GetGenericArguments()[0];
                    filterKind = VFSReferenceFilterKind.Asset;
                    typeLabel = expectedType.Name;
                    return;
                }
                t = t.BaseType;
            }

            expectedType = typeof(UnityEngine.Object);
            filterKind = VFSReferenceFilterKind.Any;
            typeLabel = "VFS Asset";
        }

        private static GUIStyle GetObjectFieldBoxStyle()
        {
            if (objectFieldBoxStyle == null)
            {
                GUIStyle src = EditorStyles.objectField;
                objectFieldBoxStyle = new GUIStyle(src)
                {
                    padding = new RectOffset(
                        src.padding.left,
                        Mathf.Max(src.padding.right, (int)PickerButtonWidth + 2),
                        src.padding.top,
                        src.padding.bottom)
                };
            }
            return objectFieldBoxStyle;
        }

        private static GUIStyle GetPickerButtonStyle()
        {
            if (pickerButtonStyle == null)
            {
                pickerButtonStyle = GUI.skin.FindStyle("ObjectFieldButton") ?? EditorStyles.miniButtonRight;
            }
            return pickerButtonStyle;
        }
    }
}
