using System;
using UnityEngine;

namespace Nova.VFS
{
    /// <summary>
    /// 序列化只保存 Asset GUID 与可选 SubAsset 名称的弱引用基类，不产生场景/Prefab 硬引用。
    /// 无论物理文件移动还是 VFS 虚拟路径改名/多处引用均不会断链。
    /// </summary>
    [Serializable]
    public class VFSAssetReference : IEquatable<VFSAssetReference>
    {
        [SerializeField] private string guid;
        [SerializeField] private string subAssetName;

        protected virtual VFSAssetKind ReferenceKind => VFSAssetKind.Asset;

        public string Guid => guid ?? string.Empty;
        public string SubAssetName => subAssetName ?? string.Empty;
        public bool HasSubAsset => !string.IsNullOrEmpty(subAssetName);
        public bool IsValid => !string.IsNullOrEmpty(guid);

        public VFSAssetReference()
        {
        }

        public VFSAssetReference(string assetGuid, string subObjectName = null)
        {
            guid = assetGuid ?? string.Empty;
            subAssetName = subObjectName ?? string.Empty;
        }

        public bool Equals(VFSAssetReference other)
        {
            if (ReferenceEquals(other, null))
                return false;
            return ReferenceKind == other.ReferenceKind &&
                   string.Equals(Guid, other.Guid, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(SubAssetName, other.SubAssetName, StringComparison.Ordinal);
        }

        public override bool Equals(object obj) => obj is VFSAssetReference other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = (int)ReferenceKind;
                hash = (hash * 397) ^ StringComparer.OrdinalIgnoreCase.GetHashCode(Guid);
                hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(SubAssetName);
                return hash;
            }
        }

        public override string ToString()
        {
            if (!IsValid)
                return "VFSRef(Empty)";
            return HasSubAsset ? $"VFSRef({guid}[{subAssetName}])" : $"VFSRef({guid})";
        }
    }

    /// <summary>
    /// 强类型 VFS 弱引用，支持主资产与子资产（如 Multiple Sprite / FBX 动画片段）的精确引用与加载。
    /// </summary>
    [Serializable]
    public class VFSAssetReference<T> : VFSAssetReference where T : UnityEngine.Object
    {
        public VFSAssetReference()
        {
        }

        public VFSAssetReference(string assetGuid, string subObjectName = null) : base(assetGuid, subObjectName)
        {
        }
    }

    /// <summary>
    /// 场景专用弱引用，Inspector 仅允许选择 VFS 中的场景资产。
    /// </summary>
    [Serializable]
    public sealed class VFSSceneReference : VFSAssetReference
    {
        protected override VFSAssetKind ReferenceKind => VFSAssetKind.Scene;

        public VFSSceneReference()
        {
        }

        public VFSSceneReference(string sceneGuid) : base(sceneGuid)
        {
        }
    }

    /// <summary>
    /// Raw 原始文件专用弱引用，Inspector 仅允许选择命中 Raw 白名单的原始文件。
    /// </summary>
    [Serializable]
    public sealed class VFSRawReference : VFSAssetReference
    {
        protected override VFSAssetKind ReferenceKind => VFSAssetKind.RawFile;

        public VFSRawReference()
        {
        }

        public VFSRawReference(string rawFileGuid) : base(rawFileGuid)
        {
        }
    }
}
