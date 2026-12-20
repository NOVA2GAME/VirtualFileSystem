using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Nova.VFS
{
    /// <summary>
    /// VFS 运行时核心验证用例单一真相源（无 NUnit / Editor 依赖）：
    /// 由 Editor PlayMode 回归套件（VFSRuntimeLoadingPlayModeTests）与独立真机 Player（VFSTestBoot）共同调用，
    /// 保证“快速 PlayMode 验证”与“最终真机 .exe 兜底验证”执行完全同一套断言路径，改一处两边同步生效。
    /// </summary>
    public static class VFSValidationCases
    {
        public static void CheckQueriesAndPrefix()
        {
            Require(VirtualFileSystem.IsInitialized, "VFS 未初始化。");
            Require(VirtualFileSystem.Contains("TestVFS/Hero"), "Contains(TestVFS/Hero) 应为 true。");
            Require(VirtualFileSystem.Contains("testvfs/hero"), "Contains 应不区分大小写。");
            Require(!VirtualFileSystem.Contains("TestVFS/NotExists"), "不存在的路径 Contains 应为 false。");
            Require(VirtualFileSystem.IsLocallyReady("TestVFS/Hero"), "IsLocallyReady(TestVFS/Hero) 应为 true。");
            Require(!VirtualFileSystem.IsLocallyReady("TestVFS/NotExists"), "不存在的路径 IsLocallyReady 应为 false。");

            IReadOnlyList<string> mergeIcons = VirtualFileSystem.GetAssetPaths("TestVFS/03_MergeIcons", recursive: true);
            Require(mergeIcons.Count == 12, $"03_MergeIcons 应枚举出 12 个图标路径，实际为 {mergeIcons.Count}。");

            IReadOnlyList<string> topLevel = VirtualFileSystem.GetAssetPaths("TestVFS", recursive: false);
            Require(topLevel.Any(p => string.Equals(p, "TestVFS/Hero", StringComparison.OrdinalIgnoreCase)),
                "非递归枚举 TestVFS 应包含顶层 Hero。");
            Require(!topLevel.Any(p => p.IndexOf("03_MergeIcons/", StringComparison.OrdinalIgnoreCase) >= 0),
                "非递归枚举 TestVFS 不应包含子目录 03_MergeIcons 内的节点。");
        }

        public static async UniTask CheckPrefabsChainCycleAndShadersAsync(
            VFSAssetReference<GameObject>[] prefabRefs = null,
            List<GameObject> spawnedPreviewInstances = null,
            List<Action> keepReleases = null,
            CancellationToken ct = default)
        {
            string[] fallbackPaths =
            {
                "TestVFS/Hero",
                "TestVFS/Boss",
                "TestVFS/Weapon",
                "TestVFS/CycleA",
                "TestVFS/CycleB",
                "TestVFS/CoinsA/Common_Coin"
            };

            bool useRefs = prefabRefs != null && prefabRefs.Length == fallbackPaths.Length;
            var localReleases = new List<Action>(fallbackPaths.Length);
            var prefabs = new GameObject[fallbackPaths.Length];

            try
            {
                for (int i = 0; i < fallbackPaths.Length; i++)
                {
                    AsyncAssetHandle<GameObject> handle = useRefs
                        ? VirtualFileSystem.LoadAssetAsync(prefabRefs[i])
                        : VirtualFileSystem.LoadAssetAsync<GameObject>(fallbackPaths[i]);
                    localReleases.Add(handle.Release);
                    await handle.ToUniTask(ct);
                    ct.ThrowIfCancellationRequested();
                    Require(handle.IsSucceed && handle.Asset != null, $"Prefab 加载失败[{i}]: {handle.Error}");
                    prefabs[i] = handle.Asset;
                }

                VFSTestPeerLink bossLink = prefabs[1].GetComponent<VFSTestPeerLink>();
                VFSTestPeerLink cycleALink = prefabs[3].GetComponent<VFSTestPeerLink>();
                VFSTestPeerLink cycleBLink = prefabs[4].GetComponent<VFSTestPeerLink>();

                Require(bossLink != null && ReferenceEquals(bossLink.Peer, prefabs[2]), "Boss -> Weapon 显式链引用错误或脚本丢失。");
                Require(cycleALink != null && cycleBLink != null, "CycleA/B 上的 VFSTestPeerLink 脚本丢失。");
                Require(ReferenceEquals(cycleALink.Peer, prefabs[4]) && ReferenceEquals(cycleBLink.Peer, prefabs[3]),
                    "CycleA/B 未保持真实资产级互引。");

                for (int i = 0; i < prefabs.Length; i++)
                {
                    Renderer[] renderers = prefabs[i].GetComponentsInChildren<Renderer>(true);
                    for (int r = 0; r < renderers.Length; r++)
                    {
                        Material[] mats = renderers[r].sharedMaterials;
                        for (int m = 0; m < mats.Length; m++)
                        {
                            Material mat = mats[m];
                            Require(mat != null && mat.shader != null && mat.shader.isSupported &&
                                    mat.shader.name != "Hidden/InternalErrorShader",
                                $"材质或自定义 Shader 无效（变粉/不支持）：{prefabs[i].name}");
                        }
                    }
                }

                if (spawnedPreviewInstances != null)
                {
                    spawnedPreviewInstances.Add(UnityEngine.Object.Instantiate(prefabs[0], new Vector3(-1.5f, 0f, 0f), Quaternion.identity));
                    spawnedPreviewInstances.Add(UnityEngine.Object.Instantiate(prefabs[1], new Vector3(1.5f, 0f, 0f), Quaternion.identity));
                }

                if (keepReleases != null)
                {
                    keepReleases.AddRange(localReleases);
                    localReleases.Clear();
                }
            }
            finally
            {
                for (int i = localReleases.Count - 1; i >= 0; i--)
                    localReleases[i]();
            }
        }

        public static async UniTask CheckMultiPathCoinAsync(
            string coinPathA = "TestVFS/CoinsA/Common_Coin",
            string coinPathB = "TestVFS/CoinsB/Common_Coin",
            CancellationToken ct = default)
        {
            using (AssetHandle<GameObject> coinA = VirtualFileSystem.LoadAsset<GameObject>(coinPathA))
            using (AsyncAssetHandle<GameObject> coinB = VirtualFileSystem.LoadAssetAsync<GameObject>(coinPathB))
            {
                await coinB.ToUniTask(ct);
                ct.ThrowIfCancellationRequested();
                Require(coinA.IsSucceed && coinA.Asset != null, $"第一条 Coin 路径加载失败：{coinPathA}，{coinA.Error}");
                Require(coinB.IsSucceed && coinB.Asset != null, $"第二条 Coin 路径加载失败：{coinPathB}，{coinB.Error}");
                Require(ReferenceEquals(coinA.Asset, coinB.Asset), "同 GUID 双虚拟路径必须复用同一份资产对象（零冗余）。");
            }
        }

        public static async UniTask CheckSubAssetsSingleAndAllAsync(
            VFSAssetReference<Sprite>[] sliceRefs = null,
            Action<Sprite> onBlueSpriteReady = null,
            List<Action> keepReleases = null,
            CancellationToken ct = default)
        {
            string[] expectedNames = { "Slice_Red", "Slice_Green", "Slice_Blue", "Slice_Yellow" };
            bool useRefs = sliceRefs != null && sliceRefs.Length == expectedNames.Length;

            // 1. 单个子资产（同步 + 异步 / 弱引用）
            using (AssetHandle<Sprite> blueSync = VirtualFileSystem.LoadSubAsset<Sprite>("TestVFS/Test_SpriteSheet", "Slice_Blue"))
            {
                Require(blueSync.IsSucceed && blueSync.Asset != null, $"同步加载子资产失败: {blueSync.Error}");
                Require(blueSync.Asset.name == "Slice_Blue" && blueSync.Asset.rect.width == 128f && blueSync.Asset.rect.height == 128f,
                    $"Slice_Blue 尺寸或名称不匹配: {blueSync.Asset.name} / {blueSync.Asset.rect}");
            }

            for (int i = 0; i < expectedNames.Length; i++)
            {
                AsyncAssetHandle<Sprite> subAsync = useRefs
                    ? VirtualFileSystem.LoadAssetAsync(sliceRefs[i])
                    : VirtualFileSystem.LoadSubAssetAsync<Sprite>("TestVFS/Test_SpriteSheet", expectedNames[i]);

                bool keptForPreview = false;
                try
                {
                    await subAsync.ToUniTask(ct);
                    ct.ThrowIfCancellationRequested();
                    Require(subAsync.IsSucceed && subAsync.Asset != null, $"异步加载子资产失败[{expectedNames[i]}]: {subAsync.Error}");
                    Require(subAsync.Asset.name == expectedNames[i] && subAsync.Asset.rect.width == 128f && subAsync.Asset.rect.height == 128f,
                        $"子 Sprite 不匹配：期望 {expectedNames[i]}，实际 {subAsync.Asset.name} / {subAsync.Asset.rect}");

                    if (i == 2 && onBlueSpriteReady != null)
                    {
                        onBlueSpriteReady(subAsync.Asset);
                        if (keepReleases != null)
                        {
                            keepReleases.Add(subAsync.Release);
                            keptForPreview = true;
                        }
                    }
                }
                finally
                {
                    if (!keptForPreview)
                        subAsync.Release();
                }
            }

            // 2. 全量同类型子资产（同步 + 异步 + TryGet）
            using (SubAssetsHandle<Sprite> allSync = VirtualFileSystem.LoadAllSubAssets<Sprite>("TestVFS/Test_SpriteSheet"))
            {
                Require(allSync.IsSucceed && allSync.Assets.Count == 4, $"同步 LoadAllSubAssets 应返回 4 张切片，实际 {allSync.Assets.Count}。");
                Require(allSync.TryGet("Slice_Green", out Sprite green) && green != null && green.name == "Slice_Green", "TryGet(Slice_Green) 失败。");
                Require(!allSync.TryGet("NoSuchSlice", out _), "不存在的子资产 TryGet 应返回 false。");
            }

            using (AsyncSubAssetsHandle<Sprite> allAsync = VirtualFileSystem.LoadAllSubAssetsAsync<Sprite>("TestVFS/Test_SpriteSheet"))
            {
                await allAsync.ToUniTask(ct);
                ct.ThrowIfCancellationRequested();
                Require(allAsync.IsSucceed && allAsync.Assets.Count == 4, $"异步 LoadAllSubAssetsAsync 应返回 4 张切片，实际 {allAsync.Assets.Count}。");
                Require(allAsync.TryGet("Slice_Yellow", out Sprite yellow) && yellow != null && yellow.name == "Slice_Yellow", "TryGet(Slice_Yellow) 失败。");
            }
        }

        public static async UniTask CheckManagedInstantiateAndCloneSelfHealAsync(
            string targetVfsPath = "TestVFS/Weapon",
            CancellationToken ct = default)
        {
            int baseRef = GetAssetRefCount(targetVfsPath);

            // 1. 同步托管实例化 + 激活态原生误克隆自愈
            GameObject go1 = VirtualFileSystem.Instantiate(targetVfsPath, new Vector3(0f, -20f, 0f), Quaternion.identity);
            Require(go1 != null && go1.activeInHierarchy, $"同步 Instantiate({targetVfsPath}) 失败。");
            Require(GetAssetRefCount(targetVfsPath) == baseRef + 1, "托管实例化后引用计数应 +1。");

            GameObject go2 = UnityEngine.Object.Instantiate(go1);
            Require(go2 != null, "原生克隆失败。");
            Require(GetAssetRefCount(targetVfsPath) == baseRef + 2, "激活态原生误克隆应在 Awake() 自动补领独立租约。");

            // 销毁原体并卸载无引用包：克隆体仍活着，计数必须维持 baseRef + 1（绝不变孤儿）
            VirtualFileSystem.ReleaseInstance(go1);
            await UniTask.Yield(ct);
            await VirtualFileSystem.UnloadUnusedAsync();
            Require(GetAssetRefCount(targetVfsPath) == baseRef + 1, "原物体销毁后，克隆体仍应持有有效引用计数。");

            // 用 Unity 原生 Destroy 销毁克隆体，引用计数应归还至 baseRef
            UnityEngine.Object.Destroy(go2);
            await UniTask.Yield(ct);
            await VirtualFileSystem.UnloadUnusedAsync();
            Require(GetAssetRefCount(targetVfsPath) == baseRef, "全部实例销毁后，引用计数应完整归还。");

            // 2. 异步托管实例化成功与取消（取消绝不能生成孤儿物体）
            AsyncInstantiateHandle instAsync = VirtualFileSystem.InstantiateAsync(targetVfsPath, new Vector3(0f, -25f, 0f), Quaternion.identity);
            await instAsync.ToUniTask(ct);
            Require(instAsync.IsSucceed && instAsync.Instance != null, $"InstantiateAsync 失败: {instAsync.Error}");
            VirtualFileSystem.ReleaseInstance(instAsync.Instance);
            await UniTask.Yield(ct);
            await VirtualFileSystem.UnloadUnusedAsync();

            AsyncInstantiateHandle canceledInst = VirtualFileSystem.InstantiateAsync(targetVfsPath);
            canceledInst.Cancel();
            await canceledInst.ToUniTask(ct);
            try
            {
                Require(canceledInst.Status == VFSStatus.Canceled && canceledInst.Instance == null,
                    $"取消的异步实例化不应生成孤儿 GameObject（Status={canceledInst.Status}, HasInstance={canceledInst.Instance != null}, BaseRef={baseRef}）。");
            }
            finally
            {
                if (canceledInst.Instance != null)
                    VirtualFileSystem.ReleaseInstance(canceledInst.Instance);
            }
            await UniTask.Yield(ct);
            await VirtualFileSystem.UnloadUnusedAsync();
            Require(GetAssetRefCount(targetVfsPath) == baseRef, "取消后的异步实例化不应泄漏引用计数。");
        }

        public static async UniTask CheckRawFilesAsync(
            VFSRawReference configRef = null,
            VFSRawReference blobRef = null,
            CancellationToken ct = default)
        {
            // 1. 同步 LoadRawFile（FilePath + ReadAllText + OpenRead 流式读 + 可选内存缓存复用）
            using (RawAssetHandle cfg = configRef != null && configRef.IsValid
                ? VirtualFileSystem.LoadRawFile(configRef)
                : VirtualFileSystem.LoadRawFile("TestVFS/TestConfig"))
            {
                Require(cfg.IsSucceed && !string.IsNullOrEmpty(cfg.FilePath) && File.Exists(cfg.FilePath),
                    $"同步 RawFile 加载或物理路径校验失败: {cfg.Error}");

                string text = cfg.ReadAllText(Encoding.ASCII);
                Require(text != null && text.StartsWith("NOVA_VFS_TEST_V1\n", StringComparison.Ordinal), "TestConfig 文件头错误。");

                byte[] header = Encoding.ASCII.GetBytes("NOVA_VFS_TEST_V1\n");
                int expectedTotal = 16 * 1024 + header.Length;
                using (Stream stream = cfg.OpenRead())
                {
                    Require(stream != null && stream.Length == expectedTotal, $"OpenRead 流长度不匹配: {stream?.Length}");
                }

                byte[] cached1 = cfg.ReadAllBytes(cacheInMemory: true);
                byte[] cached2 = cfg.CacheBytes();
                Require(ReferenceEquals(cached1, cached2), "开启内存缓存后应复用同一份 byte[] 引用。");
                VerifyDeterministicPayload(cached1, header.Length, 16 * 1024);
            }

            // 2. 异步 LoadRawFileAsync（DefaultAsset 自动 Raw）
            using (AsyncRawAssetHandle blob = blobRef != null && blobRef.IsValid
                ? VirtualFileSystem.LoadRawFileAsync(blobRef)
                : VirtualFileSystem.LoadRawFileAsync("TestVFS/TestBlob"))
            {
                await blob.ToUniTask(ct);
                ct.ThrowIfCancellationRequested();
                Require(blob.IsSucceed && !string.IsNullOrEmpty(blob.FilePath) && File.Exists(blob.FilePath),
                    $"异步 RawFile 加载失败: {blob.Error}");
                byte[] bytes = blob.ReadAllBytes();
                Require(bytes != null && bytes.Length == 512 * 1024, $"TestBlob 长度不匹配: {bytes?.Length}");
                VerifyDeterministicPayload(bytes, 0, 512 * 1024);
            }

            // 3. 单文件 AssetAndRaw（TestVFS/03_MergeIcons/Icon_01，位于 ReferenceFolder + MergeBundle）：
            // 同路径 & 同真实 GUID 同时可读 Sprite（AB）与原始 PNG 字节（RawFile）
            const string dualPath = "TestVFS/03_MergeIcons/Icon_01";
            const string dualGuid = "8bc6265202e2d714c94587a02cf5885a";
            var dualSpriteRef = new VFSAssetReference<Sprite>(dualGuid);
            var dualRawRef = new VFSRawReference(dualGuid);

            Require(VirtualFileSystem.Contains(dualSpriteRef), "AssetAndRaw 的 Icon_01 必须命中 Sprite 弱引用索引。");
            Require(VirtualFileSystem.Contains(dualRawRef), "AssetAndRaw 的 Icon_01 必须命中 Raw 弱引用索引。");

            using (AssetHandle<Sprite> spriteByPath = VirtualFileSystem.LoadAsset<Sprite>(dualPath))
            using (AssetHandle<Sprite> spriteByRef = VirtualFileSystem.LoadAsset(dualSpriteRef))
            using (RawAssetHandle rawByPath = VirtualFileSystem.LoadRawFile(dualPath))
            using (RawAssetHandle rawByRef = VirtualFileSystem.LoadRawFile(dualRawRef))
            {
                Require(spriteByPath.IsSucceed && spriteByPath.Asset != null, $"AssetAndRaw 按路径加载 Sprite 失败: {spriteByPath.Error}");
                Require(spriteByRef.IsSucceed && ReferenceEquals(spriteByPath.Asset, spriteByRef.Asset),
                    $"AssetAndRaw 按 GUID 加载 Sprite 应复用同一对象: {spriteByRef.Error}");
                Require(rawByPath.IsSucceed && !string.IsNullOrEmpty(rawByPath.FilePath) && File.Exists(rawByPath.FilePath),
                    $"AssetAndRaw 按路径加载 Raw 失败: {rawByPath.Error}");
                Require(rawByRef.IsSucceed && string.Equals(rawByPath.FilePath, rawByRef.FilePath, StringComparison.OrdinalIgnoreCase),
                    $"AssetAndRaw 按 GUID 加载 Raw 应指向同一物理文件: {rawByRef.Error}");

                byte[] pngBytes = rawByPath.ReadAllBytes();
                VerifyPngMagicHeader(pngBytes, dualPath);
            }

            // 4. 单文件 RawOnly（TestVFS/03_MergeIcons/Icon_02，位于 ReferenceFolder + MergeBundle）：
            // 仅导出原 PNG 字节且自动排除出 MergeBundle，LoadAsset<Sprite> 静默失败而 LoadRawFileAsync 成功
            const string rawOnlyPath = "TestVFS/03_MergeIcons/Icon_02";
            const string rawOnlyGuid = "db203e28de6933b4da56382c9d7d1a51";
            var rawOnlySpriteRef = new VFSAssetReference<Sprite>(rawOnlyGuid);
            var rawOnlyRawRef = new VFSRawReference(rawOnlyGuid);

            Require(!VirtualFileSystem.Contains(rawOnlySpriteRef), "RawOnly 的 Icon_02 不应出现在普通资产索引中。");
            Require(VirtualFileSystem.Contains(rawOnlyRawRef), "RawOnly 的 Icon_02 必须出现在 Raw 索引中。");

            using (AssetHandle<Sprite> shouldFail = VirtualFileSystem.LoadAsset<Sprite>(rawOnlyPath))
            {
                Require(!shouldFail.IsSucceed && shouldFail.Status == VFSStatus.Failed,
                    "RawOnly 资产调用 LoadAsset<Sprite> 必须静默失败。");
            }

            using (AsyncRawAssetHandle rawOnlyAsync = VirtualFileSystem.LoadRawFileAsync(rawOnlyPath))
            using (RawAssetHandle rawOnlyByRef = VirtualFileSystem.LoadRawFile(rawOnlyRawRef))
            {
                await rawOnlyAsync.ToUniTask(ct);
                ct.ThrowIfCancellationRequested();
                Require(rawOnlyAsync.IsSucceed && File.Exists(rawOnlyAsync.FilePath),
                    $"RawOnly 异步 Raw 加载失败: {rawOnlyAsync.Error}");
                Require(rawOnlyByRef.IsSucceed && string.Equals(rawOnlyAsync.FilePath, rawOnlyByRef.FilePath, StringComparison.OrdinalIgnoreCase),
                    $"RawOnly 按 GUID 加载 Raw 失败: {rawOnlyByRef.Error}");

                byte[] pngBytes = rawOnlyAsync.ReadAllBytes();
                VerifyPngMagicHeader(pngBytes, rawOnlyPath);
            }
        }

        private static void VerifyPngMagicHeader(byte[] bytes, string label)
        {
            Require(bytes != null && bytes.Length >= 8, $"{label} 原始 PNG 字节长度异常: {bytes?.Length ?? 0}");
            bool validPng =
                bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
                bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A;
            Require(validPng, $"{label} 导出的 RawFile 不是有效的原始 PNG 文件头。");
        }

        public static async UniTask CheckScenesAllowActivationAndAutoReleaseAsync(
            VFSSceneReference[] levelRefs = null,
            CancellationToken ct = default)
        {
            bool useRefs = levelRefs != null && levelRefs.Length >= 2 &&
                           levelRefs[0] != null && levelRefs[0].IsValid &&
                           levelRefs[1] != null && levelRefs[1].IsValid;

            // 1. 同步 Additive 加载 -> 等 Unity 下一帧完成集成 -> 原生 UnloadSceneAsync -> 验证 sceneUnloaded 自动回收 SceneBundle
            SceneHandle syncScene = useRefs
                ? VirtualFileSystem.LoadScene(levelRefs[0], LoadSceneMode.Additive)
                : VirtualFileSystem.LoadScene("TestVFS/VFS_LevelA", LoadSceneMode.Additive);
            Require(syncScene.IsSucceed && syncScene.Scene.name == "VFS_LevelA", $"同步场景加载失败: {syncScene.Error}");
            Require(HasTrackedScene("VFS_LevelA"), "同步场景加载后应出现在诊断场景列表中。");

            while (!syncScene.Scene.isLoaded)
                await UniTask.Yield(ct);

            AsyncOperation unloadA = SceneManager.UnloadSceneAsync(syncScene.Scene);
            Require(unloadA != null, "原生 UnloadSceneAsync(VFS_LevelA) 返回空。");
            await unloadA;
            await VirtualFileSystem.UnloadUnusedAsync();
            Require(!HasTrackedScene("VFS_LevelA"), "原生卸载场景后 VFS 必须通过 sceneUnloaded 自动移除场景记录。");
            Require(!HasAnyLoadedSceneBundle(), "场景卸载后对应 SceneBundle 应自动归零并可回收。");

            // 2. 异步 Additive 加载 + AllowSceneActivation = false -> true
            AsyncSceneHandle asyncScene = useRefs
                ? VirtualFileSystem.LoadSceneAsync(levelRefs[1], mode: LoadSceneMode.Additive, allowSceneActivation: false)
                : VirtualFileSystem.LoadSceneAsync("TestVFS/VFS_LevelB", mode: LoadSceneMode.Additive, allowSceneActivation: false);

            Require(!asyncScene.AllowSceneActivation, "AllowSceneActivation 初始应为 false。");
            float deadline = Time.realtimeSinceStartup + 5f;
            while (asyncScene.Progress < 0.9f && Time.realtimeSinceStartup < deadline)
                await UniTask.Yield(ct);
            Require(!asyncScene.IsDone, "AllowSceneActivation=false 时场景不应提前激活完成。");

            asyncScene.AllowSceneActivation = true;
            Require(asyncScene.AllowSceneActivation, "AllowSceneActivation 写入 true 未生效。");
            await asyncScene.ToUniTask(ct);
            Require(asyncScene.IsSucceed && asyncScene.Scene.name == "VFS_LevelB", $"异步场景加载失败: {asyncScene.Error}");

            await SceneManager.UnloadSceneAsync(asyncScene.Scene);
            await VirtualFileSystem.UnloadUnusedAsync();
            Require(!HasTrackedScene("VFS_LevelB"), "VFS_LevelB 卸载后应自动从场景列表移除。");

            // 3. 挂起态 Cancel（Additive）自动清理不卡异步队列
            AsyncSceneHandle canceledScene = useRefs
                ? VirtualFileSystem.LoadSceneAsync(levelRefs[0], mode: LoadSceneMode.Additive, allowSceneActivation: false)
                : VirtualFileSystem.LoadSceneAsync("TestVFS/VFS_LevelA", mode: LoadSceneMode.Additive, allowSceneActivation: false);
            await UniTask.Yield(ct);
            canceledScene.Cancel();
            await canceledScene.ToUniTask(ct);
            Require(canceledScene.Status == VFSStatus.Canceled, "挂起态取消后状态应为 Canceled。");

            for (int i = 0; i < 5; i++)
                await UniTask.Yield(ct);
            Require(!SceneManager.GetSceneByName("VFS_LevelA").isLoaded, "取消后的 Additive 场景不应残留加载态。");
            await VirtualFileSystem.UnloadUnusedAsync();
        }

        public static async UniTask CheckConcurrentAsyncLoadAndCancelIsolationAsync(
            string targetVfsPath = "TestVFS/Boss",
            CancellationToken ct = default)
        {
            int baseRef = GetAssetRefCount(targetVfsPath);
            AsyncAssetHandle<GameObject> consumerA = VirtualFileSystem.LoadAssetAsync<GameObject>(targetVfsPath);
            AsyncAssetHandle<GameObject> consumerB = VirtualFileSystem.LoadAssetAsync<GameObject>(targetVfsPath);

            consumerA.Cancel();
            Require(consumerA.Status == VFSStatus.Canceled, "取消后 consumerA 状态应为 Canceled。");
            consumerA.Dispose();
            Require(!consumerA.IsValid, "Dispose 后 consumerA 应失效。");

            await consumerB.ToUniTask(ct);
            Require(consumerB.IsSucceed && consumerB.Asset != null,
                $"消费者 A 取消不应导致共享加载的消费者 B 失败: {consumerB.Error}");

            consumerB.Dispose();
            await VirtualFileSystem.UnloadUnusedAsync();
            Require(GetAssetRefCount(targetVfsPath) == baseRef, "并发加载全部释放后引用计数应还原。");
        }

        public static async UniTask CheckSyncTakeoverOfInFlightAsyncLoadAsync(
            string targetVfsPath = "TestVFS/Hero",
            CancellationToken ct = default)
        {
            await VirtualFileSystem.UnloadUnusedAsync();

            // 同帧先发起本地异步加载，紧接着同步加载同一资产，触发 Unity 官方支持的同步接管机制
            using (AsyncAssetHandle<GameObject> asyncHandle = VirtualFileSystem.LoadAssetAsync<GameObject>(targetVfsPath))
            using (AssetHandle<GameObject> syncHandle = VirtualFileSystem.LoadAsset<GameObject>(targetVfsPath))
            {
                Require(syncHandle.IsSucceed && syncHandle.Asset != null, $"同步接管失败: {syncHandle.Error}");
                await asyncHandle.ToUniTask(ct);
                Require(asyncHandle.IsSucceed && asyncHandle.Asset != null, $"被接管的异步句柄应平稳完成: {asyncHandle.Error}");
                Require(ReferenceEquals(syncHandle.Asset, asyncHandle.Asset), "同步接管与异步句柄应返回同一资产对象。");
            }
        }

        public static int GetAssetRefCount(string vfsPath)
        {
            VFSRuntimeSnapshot snap = VirtualFileSystem.CaptureDiagnosticsSnapshot();
            int sum = 0;
            for (int i = 0; i < snap.Assets.Count; i++)
            {
                if (string.Equals(snap.Assets[i].VfsPath, vfsPath, StringComparison.OrdinalIgnoreCase))
                    sum += snap.Assets[i].RefCount;
            }
            return sum;
        }

        private static bool HasTrackedScene(string sceneName)
        {
            VFSRuntimeSnapshot snap = VirtualFileSystem.CaptureDiagnosticsSnapshot();
            return snap.Scenes.Any(s => string.Equals(s.SceneName, sceneName, StringComparison.OrdinalIgnoreCase));
        }

        private static bool HasAnyLoadedSceneBundle()
        {
            VFSRuntimeSnapshot snap = VirtualFileSystem.CaptureDiagnosticsSnapshot();
            return snap.Packages.Any(p => p.PackageType == VFSPackageType.SceneBundle);
        }

        private static void VerifyDeterministicPayload(byte[] bytes, int offset, int length)
        {
            for (int i = 0; i < length; i++)
            {
                byte expected = (byte)((i * 31 + 17) & 0xFF);
                if (bytes[offset + i] != expected)
                    throw new InvalidOperationException($"RawFile 内容校验失败：偏移 {i}（期望 {expected}，实际 {bytes[offset + i]}）。");
            }
        }

        private static void Require(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException(message);
        }
    }
}
