param(
    [string]$ProjectRoot = (Split-Path $PSScriptRoot -Parent),
    [string]$UnityEditorRoot = 'D:\Unity\2022.3.53f1c1\Editor'
)

$ErrorActionPreference = 'Stop'

$dotnetExe = Join-Path $UnityEditorRoot 'Data\NetCoreRuntime\dotnet.exe'
$cscDll = Join-Path $UnityEditorRoot 'Data\DotNetSdkRoslyn\csc.dll'
if (!(Test-Path $dotnetExe) -or !(Test-Path $cscDll)) {
    throw "Unity compiler not found under $UnityEditorRoot"
}

$tempDir = Join-Path $env:TEMP ('VFS_V2_Verify_' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempDir | Out-Null

function Invoke-UnityCsc {
    param(
        [string]$AssemblyName,
        [string[]]$SourceFiles,
        [string]$BaseRsp,
        [string[]]$ExtraRefs = @(),
        [string[]]$ExtraDefines = @(),
        [bool]$ExpectFailure = $false
    )

    $outDll = Join-Path $tempDir ($AssemblyName + '.dll')
    $rspOut = Join-Path $tempDir ($AssemblyName + '.rsp')

    $argsList = [Collections.Generic.List[string]]::new()
    $argsList.Add('-target:library')
    $argsList.Add('-langversion:9.0')
    $argsList.Add('-nullable:disable')
    $argsList.Add('-nostdlib+')
    $argsList.Add('-noconfig')
    $argsList.Add("-out:`"$outDll`"")

    foreach ($line in Get-Content -LiteralPath $BaseRsp) {
        if ($line.StartsWith('-define:')) {
            $argsList.Add($line)
        }
        elseif ($line.StartsWith('-r:')) {
            $refPath = $line.Substring(3).Trim('"')
            if (![IO.Path]::IsPathRooted($refPath)) { $refPath = Join-Path $ProjectRoot $refPath }
            if ([IO.Path]::GetFileName($refPath) -match '^(Nova\.)?VirtualFileSystem(\.Editor)?(\.ref)?\.dll$') { continue }
            if (Test-Path -LiteralPath $refPath) { $argsList.Add("-r:`"$refPath`"") }
        }
    }

    foreach ($d in $ExtraDefines) { $argsList.Add("-define:$d") }
    foreach ($r in $ExtraRefs) { $argsList.Add("-r:`"$r`"") }
    foreach ($s in $SourceFiles) { $argsList.Add("`"$s`"") }

    [IO.File]::WriteAllLines($rspOut, $argsList, [Text.UTF8Encoding]::new($false))

    $output = & $dotnetExe $cscDll "@$rspOut" 2>&1
    $exitCode = $LASTEXITCODE

    if ($ExpectFailure) {
        if ($exitCode -eq 0) {
            throw "$AssemblyName was expected to fail compilation, but succeeded."
        }
        return $null
    }

    if ($exitCode -ne 0) {
        Write-Host "=== $AssemblyName FAILED ==="
        $output | ForEach-Object { Write-Host $_ }
        throw "$AssemblyName compilation failed with exit code $exitCode."
    }

    Write-Host "$AssemblyName : $($SourceFiles.Count) files, 0 errors"
    return $outDll
}

function Test-V2Contracts {
    param([string]$Label, [string]$RuntimeDll, [string]$BaseRsp)

    $validCs = Join-Path $tempDir 'ValidV2Contract.cs'
    @"
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.SceneManagement;
using Nova.VFS;

public static class ValidV2Usage
{
    public static async UniTask Run(
        VFSAssetReference<GameObject> prefabRef,
        VFSAssetReference<Transform> compRef,
        VFSAssetReference<Sprite> spriteRef,
        VFSSceneReference sceneRef,
        VFSRawReference rawRef)
    {
        await VirtualFileSystem.InitAsync();
        await VirtualFileSystem.InitAsync(async dl => { dl.Start(); await dl; }, CancellationToken.None);
        VirtualFileSystem.LogLoadErrors = true;
        VirtualFileSystem.IdleUnloadDelaySeconds = 10f;
        VirtualFileSystem.SetIdleUnloadDelay(0f);
        VFSRuntimeMonitor.SetEnabled(true);
        VFSRuntimeMonitor.Show();
        VFSRuntimeMonitor.Hide();
        VFSRuntimeMonitor.Toggle();
        VFSRuntimeMonitor.SetEnabled(false);
        await VirtualFileSystem.PreloadResidentShadersAsync(warmUpVariants: true);

        bool ready = VirtualFileSystem.IsLocallyReady("UI/Main");
        bool prefixReady = VirtualFileSystem.IsLocallyReadyByPrefix("UI", recursive: true);
        bool refReady = prefabRef.Contains() && prefabRef.IsLocallyReady() && compRef.Contains() && sceneRef.Contains() && rawRef.Contains();
        var paths = VirtualFileSystem.GetAssetPaths("UI", recursive: true);

        using (AssetHandle syncByType = VirtualFileSystem.LoadAsset("UI/Main", typeof(GameObject))) { }
        using (AssetHandle syncRefByType = VirtualFileSystem.LoadAsset((VFSAssetReference)prefabRef, typeof(GameObject))) { }
        using (AssetHandle<GameObject> syncPrefab = VirtualFileSystem.LoadAsset<GameObject>("UI/Main")) { GameObject go1 = syncPrefab.Asset; }
        using (AssetHandle<GameObject> syncRef = prefabRef.LoadAsset()) { }
        using (AssetHandle<Transform> compSync = compRef.LoadAsset()) { }
        using (AssetHandle subSyncByType = VirtualFileSystem.LoadSubAsset("UI/Sheet", "Icon_0", typeof(Sprite))) { }
        using (AssetHandle<Sprite> subSync = VirtualFileSystem.LoadSubAsset<Sprite>("UI/Sheet", "Icon_0")) { }
        using (SubAssetsHandle<Sprite> allSubSync = VirtualFileSystem.LoadAllSubAssets<Sprite>("UI/Sheet"))
        {
            var list = allSubSync.Assets;
            allSubSync.TryGet("Icon_0", out _);
        }
        using (SubAssetsHandle<Sprite> allSubByRef = spriteRef.LoadAllSubAssets()) { }

        using (AsyncAssetHandle<GameObject> asyncPrefab = VirtualFileSystem.LoadAssetAsync<GameObject>("UI/Main"))
        {
            await asyncPrefab;
            asyncPrefab.OnCompleted(h => { var _ = h.Asset; });
            asyncPrefab.Cancel();
        }

        using (AsyncAssetHandle asyncByType = VirtualFileSystem.LoadAssetAsync("UI/Main", typeof(GameObject))) { await asyncByType; }
        using (AsyncAssetHandle asyncRefByType = VirtualFileSystem.LoadAssetAsync((VFSAssetReference)prefabRef, typeof(GameObject))) { await asyncRefByType; }
        using (AsyncAssetHandle<GameObject> asyncRef = prefabRef.LoadAssetAsync()) { await asyncRef.ToUniTask(); }
        using (AsyncAssetHandle<Transform> compAsync = compRef.LoadAssetAsync()) { await compAsync; }
        using (AsyncAssetHandle subAsyncByType = VirtualFileSystem.LoadSubAssetAsync("UI/Sheet", "Icon_0", typeof(Sprite))) { await subAsyncByType; }
        using (AsyncAssetHandle<Sprite> subAsync = VirtualFileSystem.LoadSubAssetAsync<Sprite>("UI/Sheet", "Icon_0")) { await subAsync; }
        using (AsyncSubAssetsHandle<Sprite> allSubAsync = VirtualFileSystem.LoadAllSubAssetsAsync<Sprite>("UI/Sheet")) { await allSubAsync; }
        using (AsyncSubAssetsHandle<Sprite> allSubAsyncByRef = spriteRef.LoadAllSubAssetsAsync()) { await allSubAsyncByRef; }

        GameObject spawned = VirtualFileSystem.Instantiate("UI/Main");
        VirtualFileSystem.ReleaseInstance(spawned);
        GameObject spawnedByExt = prefabRef.Instantiate();
        VirtualFileSystem.ReleaseInstance(spawnedByExt);
        AsyncInstantiateHandle instAsync = prefabRef.InstantiateAsync();
        await instAsync;
        GameObject spawned2 = instAsync.Instance;
        VirtualFileSystem.ReleaseInstance(spawned2);

        Transform compSpawned = VirtualFileSystem.Instantiate<Transform>("UI/Main");
        VirtualFileSystem.ReleaseInstance(compSpawned);
        Transform compSpawnedByRef = compRef.Instantiate();
        VirtualFileSystem.ReleaseInstance(compSpawnedByRef);
        AsyncInstantiateHandle<Transform> compInstAsync = compRef.InstantiateAsync();
        await compInstAsync;
        Transform compSpawned2 = compInstAsync.Instance;
        GameObject compGo = compInstAsync.GameObject;
        VirtualFileSystem.ReleaseInstance(compSpawned2);

        using (RawAssetHandle rawSync = VirtualFileSystem.LoadRawFile("Data/Cfg"))
        {
            string p = rawSync.FilePath;
            byte[] b = rawSync.ReadAllBytes(cacheInMemory: true);
            string t = rawSync.ReadAllText();
            using (var s = rawSync.OpenRead()) { }
        }
        using (AsyncRawAssetHandle rawAsync = rawRef.LoadRawFileAsync())
        {
            await rawAsync;
            byte[] c = rawAsync.CacheBytes();
        }

        SceneHandle sceneSync = sceneRef.LoadScene(LoadSceneMode.Additive);
        SceneHandle sceneSyncParams = sceneRef.LoadScene(new LoadSceneParameters(LoadSceneMode.Additive, LocalPhysicsMode.None));
        SceneHandle sceneSyncParamsStatic = VirtualFileSystem.LoadScene(sceneRef, new LoadSceneParameters(LoadSceneMode.Additive));
        Scene s1 = sceneSync.Scene;

        AsyncSceneHandle sceneAsync = sceneRef.LoadSceneAsync(mode: LoadSceneMode.Additive, allowSceneActivation: false);
        sceneAsync.AllowSceneActivation = true;
        await sceneAsync;

        VFSDownloadHandle dl = VirtualFileSystem.CreateDownloadByPrefix("Level01");
        VFSDownloadHandle dlByRef = prefabRef.CreateDownload();
        VFSDownloadHandle dlByRefs = VirtualFileSystem.CreateDownload(new VFSAssetReference[] { prefabRef, sceneRef, rawRef });
        ulong pendingBytes = dl.TotalBytes;
        int pendingCount = dl.PendingPackageCount;
        dl.Start();
        dl.Pause();
        dl.Resume();
        dl.Cancel();
        await dl;

        await VirtualFileSystem.UnloadUnusedAsync(true);
        ulong cacheBytes = VirtualFileSystem.GetPersistentCacheSizeBytes();
        VFSDiskCoverageSnapshot diskCov = await VirtualFileSystem.RefreshDiskCoverageAsync();
        bool diskComputed = diskCov.IsComputed;
        await VirtualFileSystem.ClearUnusedCacheAsync();
        await VirtualFileSystem.ClearAllCacheAsync();
        VFSRuntimeMonitor.MarkBaseline();
        bool hasBaseline = VFSRuntimeMonitor.HasBaseline;
        VFSRuntimeMonitor.ClearBaseline();
        VFSRuntimeMonitor.ClearEvents();
        VFSRuntimeSnapshot snap = VirtualFileSystem.CaptureDiagnosticsSnapshot();
        int hCount = snap.Handles.Count;
        int eCount = snap.RecentEvents.Count;
        int dlInFlight = snap.Downloads.InFlightPackageCount;
        float readyRatio = snap.DiskCoverage.LocalReadyRatio;
        VirtualFileSystem.Shutdown();
    }
}
"@ | Set-Content -LiteralPath $validCs -Encoding UTF8

    $null = Invoke-UnityCsc "ContractValid_$Label" @($validCs) $BaseRsp @($RuntimeDll)

    $rejectStatements = @(
        'await VirtualFileSystem.LoadAsset("UI/Main");',
        'await VirtualFileSystem.LoadAsset("UI/Main", typeof(Sprite));',
        'await VirtualFileSystem.LoadAsset<GameObject>("UI/Main");',
        'await VirtualFileSystem.LoadSubAsset("UI/Sheet", "Icon_0", typeof(Sprite));',
        'await VirtualFileSystem.LoadSubAsset<Sprite>("UI/Sheet", "Icon_0");',
        'await VirtualFileSystem.LoadAllSubAssets<Sprite>("UI/Sheet");',
        'await VirtualFileSystem.LoadRawFile("Data/Cfg");',
        'await VirtualFileSystem.LoadScene("Scenes/Main");',
        'await VirtualFileSystem.InitAsync(VFSPlayMode.Standalone);',
        'var _ = new VFSInitOptions();',
        'VFSRuntimeMonitor.SetToggleKey(KeyCode.F9);'
    )
    $idx = 0
    foreach ($stmt in $rejectStatements) {
        $idx++
        $badCs = Join-Path $tempDir "RejectSync_$idx.cs"
        @"
using Cysharp.Threading.Tasks;
using UnityEngine;
using Nova.VFS;
public static class RejectSyncAwait
{
    public static async UniTask Run() { $stmt }
}
"@ | Set-Content -LiteralPath $badCs -Encoding UTF8
        $null = Invoke-UnityCsc "RejectSync_${Label}_$idx" @($badCs) $BaseRsp @($RuntimeDll) @() $true
    }
    Write-Host "V2 API & Sync/Async Handle contracts ($Label): $($rejectStatements.Count + 1)/$($rejectStatements.Count + 1) passed."
}

try {
    $artifactRoot = Join-Path $ProjectRoot 'Library/Bee/artifacts'
    $runtimeRsp = Get-ChildItem $artifactRoot -Recurse -Include 'Nova.VirtualFileSystem.rsp', 'VirtualFileSystem.rsp' |
        Where-Object { (Get-Content $_.FullName) -contains '-define:UNITY_EDITOR' } |
        Sort-Object { if ($_.Name -eq 'Nova.VirtualFileSystem.rsp') { 0 } else { 1 } } |
        Select-Object -First 1
    if (!$runtimeRsp) { throw 'Unity Editor response file not found.' }
    $editorRspName = if ($runtimeRsp.Name -eq 'Nova.VirtualFileSystem.rsp') { 'Nova.VirtualFileSystem.Editor.rsp' } else { 'VirtualFileSystem.Editor.rsp' }
    $editorRsp = Join-Path $runtimeRsp.DirectoryName $editorRspName

    $runtimeFiles = @(Get-ChildItem (Join-Path $ProjectRoot 'Assets/VirtualFileSystem/Runtime') -Recurse -Filter '*.cs' | ForEach-Object { $_.FullName })
    $editorFiles = @(Get-ChildItem (Join-Path $ProjectRoot 'Assets/VirtualFileSystem/Editor') -Recurse -Filter '*.cs' | ForEach-Object { $_.FullName })
    $fixtureFiles = @(Get-ChildItem (Join-Path $ProjectRoot 'Assets/VirtualFileSystemLab/Scripts') -Recurse -Filter '*.cs' | ForEach-Object { $_.FullName })
    $fixtureEditorFiles = @(Get-ChildItem (Join-Path $ProjectRoot 'Assets/VirtualFileSystemLab/Editor') -Recurse -Filter '*.cs' | ForEach-Object { $_.FullName })
    $editTestFiles = @(Get-ChildItem (Join-Path $ProjectRoot 'Assets/VirtualFileSystemLab/Tests/EditMode') -Recurse -Filter '*.cs' | ForEach-Object { $_.FullName })
    $playTestFiles = @()
    $playTestDir = Join-Path $ProjectRoot 'Assets/VirtualFileSystemLab/Tests/PlayMode'
    if (Test-Path $playTestDir) {
        $playTestFiles = @(Get-ChildItem $playTestDir -Recurse -Filter '*.cs' | ForEach-Object { $_.FullName })
    }

    $runtimeDll = Invoke-UnityCsc 'Nova.VirtualFileSystem' $runtimeFiles $runtimeRsp.FullName
    Test-V2Contracts 'Editor' $runtimeDll $runtimeRsp.FullName

    $editorDll = Invoke-UnityCsc 'Nova.VirtualFileSystem.Editor' $editorFiles $editorRsp @($runtimeDll)

    $uiRefDll = Get-ChildItem $artifactRoot -Recurse -Filter 'UnityEngine.UI.ref.dll' | Select-Object -First 1
    $fixtureExtraRefs = @($runtimeDll)
    if ($uiRefDll) { $fixtureExtraRefs += $uiRefDll.FullName }

    $fixtureDll = $null
    if ($fixtureFiles.Count -gt 0) {
        $fixtureDll = Invoke-UnityCsc 'Nova.VirtualFileSystem.TestFixtures' $fixtureFiles $runtimeRsp.FullName $fixtureExtraRefs
    }
    if ($fixtureEditorFiles.Count -gt 0 -and $fixtureDll) {
        $null = Invoke-UnityCsc 'Nova.VirtualFileSystem.TestFixtures.Editor' $fixtureEditorFiles $editorRsp @($runtimeDll, $editorDll, $fixtureDll)
    }

    $nunitDll = Get-ChildItem (Join-Path $ProjectRoot 'Library/PackageCache') -Recurse -Filter 'nunit.framework.dll' | Select-Object -First 1
    if ($nunitDll) {
        $null = Invoke-UnityCsc 'Nova.VirtualFileSystem.Tests.EditMode' $editTestFiles $editorRsp @($runtimeDll, $editorDll, $nunitDll.FullName) @('UNITY_INCLUDE_TESTS')
        if ($playTestFiles.Count -gt 0 -and $fixtureDll) {
            $null = Invoke-UnityCsc 'Nova.VirtualFileSystem.Tests.PlayMode' $playTestFiles $editorRsp @($runtimeDll, $fixtureDll, $nunitDll.FullName) @('UNITY_INCLUDE_TESTS')
        }
    }

    $playerRsp = Get-ChildItem $artifactRoot -Recurse -Include 'Nova.VirtualFileSystem.rsp', 'VirtualFileSystem.rsp' |
        Where-Object { (Get-Content $_.FullName) -notcontains '-define:UNITY_EDITOR' } |
        Sort-Object { if ($_.Name -eq 'Nova.VirtualFileSystem.rsp') { 0 } else { 1 } } |
        Select-Object -First 1
    if ($playerRsp) {
        $playerDll = Invoke-UnityCsc 'Nova.VirtualFileSystem.Player' $runtimeFiles $playerRsp.FullName
        Test-V2Contracts 'Player' $playerDll $playerRsp.FullName
    }

    Write-Host 'ALL VFS V2 COMPILATIONS & CONTRACT CHECKS PASSED!'
}
finally {
    if (Test-Path $tempDir) { Remove-Item $tempDir -Recurse -Force -ErrorAction SilentlyContinue }
}
