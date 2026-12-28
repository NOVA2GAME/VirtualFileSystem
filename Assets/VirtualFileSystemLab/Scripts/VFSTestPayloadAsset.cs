using UnityEngine;

namespace Nova.VFS
{
    // 强制二进制序列化，避免文本展开改变用于分包阈值测试的源文件大小。
    [PreferBinarySerialization]
    public sealed class VFSTestPayloadAsset : ScriptableObject
    {
        [HideInInspector]
        public byte[] Payload;
        public Object Reference;
    }
}
