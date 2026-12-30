# Exercise the real build imports on disposable Source projects. No edits to the checkout.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$run = Join-Path $root ('.work/arch-g01/' + [guid]::NewGuid().ToString('N').Substring(0, 10))
New-Item -ItemType Directory -Path $run | Out-Null
Copy-Item -Path "$root/Directory.Build.props", "$root/Directory.Build.targets" -Destination $run
New-Item -ItemType Directory -Path "$run/build" | Out-Null
Copy-Item -Path "$root/build/*.props", "$root/build/PuddingLayerGate.*" -Destination "$run/build"
$script:passed = 0

function Write-LayerFixture([string]$Name, [string]$Items = '', [string]$Sdk = 'Microsoft.NET.Sdk', [string]$Properties = '') {
    $path = Join-Path $run "Source/$Name/$Name.csproj"
    New-Item -ItemType Directory -Force (Split-Path -Parent $path) | Out-Null
    [IO.File]::WriteAllText($path, @"
<Project Sdk="$Sdk">
  <PropertyGroup><OutputType>Library</OutputType>$Properties</PropertyGroup>
  <ItemGroup>$Items</ItemGroup>
</Project>
"@)
}

function Test-LayerBuild([string]$Case, [string]$Name, [string]$Code = '', [string]$Key = '') {
    $log = Join-Path $run "$Case.log"
    dotnet build "$run/Source/$Name/$Name.csproj" -t:Rebuild --nologo --artifacts-path "$run/out" > $log 2>&1
    $result = $LASTEXITCODE
    if ($Code) {
        $match = Select-String -LiteralPath $log -Pattern ("error " + $Code + ":.*" + [regex]::Escape($Key))
        if ($result -eq 0 -or !$match) { throw "$Case expected $Code [$Key]. See $log" }
    }
    elseif ($result -ne 0) { throw "$Case failed. See $log" }
    $script:passed++
    Write-Output "PASS $Case $Code $Key"
}

# An archived assembly is available to tests, never to a production consumer.
$fixture = "$run/Tests/Fixtures/Archived/PuddingContext/PuddingContext.csproj"
New-Item -ItemType Directory -Force (Split-Path -Parent $fixture) | Out-Null
[IO.File]::WriteAllText($fixture, '<Project Sdk="Microsoft.NET.Sdk" />')
Write-LayerFixture PuddingPlatform '<ProjectReference Include="../../Tests/Fixtures/Archived/PuddingContext/PuddingContext.csproj" />'
Test-LayerBuild archived-project PuddingPlatform PUDDING002 'PuddingPlatform|Project|PuddingContext'
dotnet build $fixture --nologo --artifacts-path "$run/out" > "$run/archived.log" 2>&1
if ($LASTEXITCODE) { throw "Cannot build archived fixture. See $run/archived.log" }
$archived = Get-ChildItem "$run/out/bin/PuddingContext" -Recurse -Filter PuddingContext.dll | Select-Object -First 1
Write-LayerFixture PuddingPlatform ('<Reference Include="PuddingContext"><HintPath>' + $archived.FullName + '</HintPath></Reference>')
Test-LayerBuild archived-assembly PuddingPlatform PUDDING003 'PuddingPlatform|ArchivedFixture|PuddingContext'
Write-LayerFixture PuddingGoalPolicy
Write-LayerFixture PuddingPlatform '<ProjectReference Include="../PuddingGoalPolicy/PuddingGoalPolicy.csproj" />' 'Microsoft.NET.Sdk' '<AllowedProjectReferences>PuddingGoalPolicy</AllowedProjectReferences>'
Test-LayerBuild restored-goal-policy PuddingPlatform

Write-LayerFixture PuddingGateway
# LLM adapters belong outside Core. Runtime consumes the factory contract only.
Write-LayerFixture PuddingCore '<ProjectReference Include="../PuddingGateway/PuddingGateway.csproj" />'
Test-LayerBuild core-gateway PuddingCore PUDDING002 'PuddingCore|Project|PuddingGateway'
Write-LayerFixture PuddingCore
Write-LayerFixture PuddingRuntime '<ProjectReference Include="../PuddingGateway/PuddingGateway.csproj" />'
Test-LayerBuild runtime-gateway PuddingRuntime PUDDING002 'PuddingRuntime|Project|PuddingGateway'
# Referencing the built adapter DLL instead of its project must also fail.
Test-LayerBuild build-gateway PuddingGateway
$adapter = Get-ChildItem "$run/out/bin/PuddingGateway" -Recurse -Filter PuddingGateway.dll | Select-Object -First 1
Write-LayerFixture PuddingRuntime ('<Reference Include="PuddingGateway"><HintPath>' + $adapter.FullName + '</HintPath></Reference>')
Test-LayerBuild runtime-gateway-closure PuddingRuntime PUDDING003 'PuddingRuntime|TransitiveProject|PuddingGateway'
Write-LayerFixture PuddingRuntime '<ProjectReference Include="../PuddingCore/PuddingCore.csproj" />'
Test-LayerBuild restored-contract PuddingRuntime

Write-LayerFixture PuddingGrep '<ProjectReference Include="../PuddingGateway/PuddingGateway.csproj" />'
Test-LayerBuild uphill PuddingGrep PUDDING002 'PuddingGrep|Project|PuddingGateway'
Write-LayerFixture PuddingGrep
Test-LayerBuild restored-L1 PuddingGrep
Write-LayerFixture PuddingNode.Agent '<ProjectReference Include="../PuddingGateway/PuddingGateway.csproj" />'
Test-LayerBuild thin-node PuddingNode.Agent PUDDING002 'PuddingNode.Agent|Project|PuddingGateway'
Write-LayerFixture PuddingNode.Agent '<ProjectReference Include="../PuddingGrep/PuddingGrep.csproj" />'
Test-LayerBuild restored-node PuddingNode.Agent
Write-LayerFixture PuddingSecretReferences '<ProjectReference Include="../PuddingGateway/PuddingGateway.csproj" />'
Test-LayerBuild lateral-adapter PuddingSecretReferences PUDDING002 'PuddingSecretReferences|Project|PuddingGateway'
Write-LayerFixture PuddingSecretReferences
Test-LayerBuild restored-adapter PuddingSecretReferences

Write-LayerFixture PuddingCliRuntime '<FrameworkReference Include="Microsoft.AspNetCore.App" />'
Test-LayerBuild framework PuddingCliRuntime PUDDING003 'PuddingCliRuntime|Framework|Microsoft.AspNetCore.App'
Write-LayerFixture PuddingCliRuntime '' 'Microsoft.NET.Sdk.Web'
Test-LayerBuild web-sdk PuddingCliRuntime PUDDING003 'PuddingCliRuntime|Sdk|Microsoft.NET.Sdk.Web'
Write-LayerFixture PuddingCliRuntime '<ProjectReference Include="../PuddingGrep/PuddingGrep.csproj" />'
Test-LayerBuild restored-L3 PuddingCliRuntime

# Runtime may only see memory contracts and the pure core. Each former exception must fail independently.
Write-LayerFixture PuddingRuntime '' 'Microsoft.NET.Sdk.Web'
Test-LayerBuild runtime-web PuddingRuntime PUDDING003 'PuddingRuntime|Sdk|Microsoft.NET.Sdk.Web'
Write-LayerFixture PuddingRuntime '<FrameworkReference Include="Microsoft.AspNetCore.App" />'
Test-LayerBuild runtime-framework PuddingRuntime PUDDING003 'PuddingRuntime|Framework|Microsoft.AspNetCore.App'
Write-LayerFixture PuddingMemoryEngine
Write-LayerFixture PuddingRuntime '<ProjectReference Include="../PuddingMemoryEngine/PuddingMemoryEngine.csproj" />'
Test-LayerBuild runtime-storage PuddingRuntime PUDDING002 'PuddingRuntime|Project|PuddingMemoryEngine'
Write-LayerFixture PuddingRuntime '<PackageReference Include="Microsoft.EntityFrameworkCore" Version="10.0.0" />'
Test-LayerBuild direct-ef PuddingRuntime PUDDING003 'PuddingRuntime|Package|Microsoft.EntityFrameworkCore'
# Simulate EF leaking through a still-permitted storage adapter. Its project waiver must not cover packages.
Write-LayerFixture PuddingLlmUsage.Storage '<PackageReference Include="Microsoft.EntityFrameworkCore.SqlServer" Version="10.0.0" />'
Write-LayerFixture PuddingRuntime '<ProjectReference Include="../PuddingLlmUsage.Storage/PuddingLlmUsage.Storage.csproj" />'
Test-LayerBuild transitive-ef PuddingRuntime PUDDING003 'PuddingRuntime|ResolvedPackage|Microsoft.EntityFrameworkCore.SqlServer'
Write-LayerFixture PuddingMemoryEngine.Core
Write-LayerFixture PuddingRuntime '<ProjectReference Include="../PuddingMemoryEngine.Core/PuddingMemoryEngine.Core.csproj" />'
Test-LayerBuild restored-runtime PuddingRuntime

# Runtime takes contracts only. Exercise both the project graph and resolved DLLs.
foreach ($capability in @('PuddingFinance', 'PuddingComputer.Windows', 'Pudding.ToolPlugins.Windows', 'PuddingEverything.Windows', 'PuddingCodeIntelligence')) {
    Write-LayerFixture $capability
    Write-LayerFixture PuddingRuntime ('<ProjectReference Include="../{0}/{0}.csproj" />' -f $capability)
    Test-LayerBuild "runtime-$capability" PuddingRuntime PUDDING002 "PuddingRuntime|Project|$capability"
    Test-LayerBuild "build-$capability" $capability
    $dll = Get-ChildItem "$run/out/bin/$capability" -Recurse -Filter "$capability.dll" | Select-Object -First 1
    Write-LayerFixture PuddingRuntime ('<Reference Include="{0}"><HintPath>{1}</HintPath></Reference>' -f $capability, $dll.FullName)
    Test-LayerBuild "closure-$capability" PuddingRuntime PUDDING003 "PuddingRuntime|TransitiveProject|$capability"
}
Write-LayerFixture PuddingRuntime '<PackageReference Include="Microsoft.CodeAnalysis.CSharp" Version="5.3.0" />'
Test-LayerBuild direct-roslyn PuddingRuntime PUDDING003 'PuddingRuntime|Package|Microsoft.CodeAnalysis.CSharp'
Write-LayerFixture PuddingGrep '<PackageReference Include="Microsoft.CodeAnalysis.CSharp" Version="5.3.0" />'
Write-LayerFixture PuddingRuntime '<ProjectReference Include="../PuddingGrep/PuddingGrep.csproj" />'
Test-LayerBuild leaf-roslyn PuddingRuntime PUDDING003 'PuddingGrep|Package|Microsoft.CodeAnalysis.CSharp'
Write-LayerFixture PuddingGrep
Write-LayerFixture PuddingRuntime '<ProjectReference Include="../PuddingTools.Contracts/PuddingTools.Contracts.csproj" />'
Write-LayerFixture PuddingTools.Contracts
Test-LayerBuild restored-tools PuddingRuntime

# Neither launcher can load Core, even when a browser reference hides the edge.
Write-LayerFixture PuddingCore
foreach ($launcher in @('PuddingDesktop', 'PuddingDesktop.WpfArchive')) {
    Write-LayerFixture $launcher '<ProjectReference Include="../PuddingCore/PuddingCore.csproj" />'
    Test-LayerBuild "direct-$launcher" $launcher PUDDING002 "$launcher|Project|PuddingCore"
}
Write-LayerFixture PuddingDesktop '<PackageReference Include="Microsoft.ML.Tokenizers" Version="2.0.0" />'
Test-LayerBuild shell-package PuddingDesktop PUDDING003 'PuddingDesktop|Package|Microsoft.ML.Tokenizers'
Write-LayerFixture PuddingBrowser.Abstractions '<ProjectReference Include="../PuddingCore/PuddingCore.csproj" />'
Write-LayerFixture PuddingDesktop '<ProjectReference Include="../PuddingBrowser.Abstractions/PuddingBrowser.Abstractions.csproj" />'
Test-LayerBuild shell-closure PuddingDesktop PUDDING003 'PuddingDesktop|TransitiveProject|PuddingCore'
Write-LayerFixture PuddingDesktop '<ProjectReference Include="../PuddingBrowser.Abstractions/PuddingBrowser.Abstractions.csproj" />' -Properties '<DisableTransitiveProjectReferences>true</DisableTransitiveProjectReferences>'
Test-LayerBuild shell-assets PuddingDesktop PUDDING003 'PuddingDesktop|TransitiveProject|PuddingCore'
Write-LayerFixture PuddingBrowser.Abstractions
Test-LayerBuild restored-shell PuddingDesktop
# The legacy endpoints accept the dispatch contract, never the Runtime implementation.
Write-LayerFixture Pudding.Legacy.P2P '<ProjectReference Include="../PuddingRuntime/PuddingRuntime.csproj" />'
Test-LayerBuild legacy-runtime Pudding.Legacy.P2P PUDDING002 'Pudding.Legacy.P2P|Project|PuddingRuntime'
Write-LayerFixture Pudding.Legacy.P2P '<ProjectReference Include="../PuddingCore/PuddingCore.csproj" />'
Test-LayerBuild restored-legacy Pudding.Legacy.P2P

# Even transitive EF visibility cannot authorize database code in the Host.
Write-LayerFixture PuddingHost '<PackageReference Include="Microsoft.EntityFrameworkCore.Sqlite" Version="10.0.0" />'
Test-LayerBuild host-ef-package PuddingHost PUDDING003 'PuddingHost|Package|Microsoft.EntityFrameworkCore.Sqlite'
Write-LayerFixture PuddingHost
$probe = Join-Path $run 'Source/PuddingHost/Probe.cs'
[IO.File]::WriteAllText($probe, 'class ControllerBase {} class Probe : ControllerBase {}')
Test-LayerBuild host-controller PuddingHost PUDDING003 'PuddingHost|Source|Probe.cs'
[IO.File]::WriteAllText($probe, 'class PlatformDbContext {} class Probe { PlatformDbContext db; }')
Test-LayerBuild host-db PuddingHost PUDDING003 'PuddingHost|Source|Probe.cs'
[IO.File]::WriteAllText($probe, 'class Probe { const string Category = "Microsoft.EntityFrameworkCore"; }')
Test-LayerBuild restored-host PuddingHost
Write-LayerFixture PuddingStudio.Api '<ProjectReference Include="../PuddingHost/PuddingHost.csproj" />'
Test-LayerBuild api-host PuddingStudio.Api PUDDING002 'PuddingStudio.Api|Project|PuddingHost'
Write-LayerFixture PuddingStudio.Api
Test-LayerBuild restored-api PuddingStudio.Api

Write-LayerFixture PuddingPlatform '' 'Microsoft.NET.Sdk.Web'
Test-LayerBuild platform-web-sdk PuddingPlatform PUDDING003 'PuddingPlatform|Sdk|Microsoft.NET.Sdk.Web'
Write-LayerFixture PuddingMcpHub
Write-LayerFixture PuddingPlatform '<ProjectReference Include="../PuddingMcpHub/PuddingMcpHub.csproj" />'
Test-LayerBuild platform-mcp-peer PuddingPlatform PUDDING002 'PuddingPlatform|Project|PuddingMcpHub'
Write-LayerFixture PuddingAgentHub.Persistence '<ProjectReference Include="../PuddingMcpHub/PuddingMcpHub.csproj" />'
Test-LayerBuild hub-storage-peer PuddingAgentHub.Persistence PUDDING002 'PuddingAgentHub.Persistence|Project|PuddingMcpHub'
Write-LayerFixture PuddingAgentHub.Persistence
Write-LayerFixture PuddingAgentHub '<ProjectReference Include="../PuddingAgentHub.Persistence/PuddingAgentHub.Persistence.csproj" />'
Test-LayerBuild hub-policy-storage PuddingAgentHub PUDDING002 'PuddingAgentHub|Project|PuddingAgentHub.Persistence'
Write-LayerFixture PuddingAgentHub
Test-LayerBuild restored-hub-policy PuddingAgentHub

# Storage adapters can use EF, but cannot see the application, Runtime, or ASP.NET Core.
Write-LayerFixture PuddingPlatform
foreach ($upper in @('PuddingPlatform', 'PuddingRuntime')) {
    Write-LayerFixture PuddingPlatform.Persistence ('<ProjectReference Include="../{0}/{0}.csproj" />' -f $upper)
    Test-LayerBuild "persistence-$upper" PuddingPlatform.Persistence PUDDING002 "PuddingPlatform.Persistence|Project|$upper"
}
Write-LayerFixture PuddingPlatform.Persistence
Write-LayerFixture PuddingTaskPolicy '<ProjectReference Include="../PuddingPlatform.Persistence/PuddingPlatform.Persistence.csproj" />'
Test-LayerBuild task-policy-storage PuddingTaskPolicy PUDDING002 'PuddingTaskPolicy|Project|PuddingPlatform.Persistence'
Write-LayerFixture PuddingTaskPolicy '<PackageReference Include="Microsoft.EntityFrameworkCore" Version="10.0.0" />'
Test-LayerBuild task-policy-ef PuddingTaskPolicy PUDDING003 'PuddingTaskPolicy|Package|Microsoft.EntityFrameworkCore'
Write-LayerFixture PuddingTaskPolicy
Test-LayerBuild restored-task-policy PuddingTaskPolicy
Write-LayerFixture PuddingPlatform.Persistence '<FrameworkReference Include="Microsoft.AspNetCore.App" />'
Test-LayerBuild persistence-web PuddingPlatform.Persistence PUDDING003 'PuddingPlatform.Persistence|Framework|Microsoft.AspNetCore.App'
Write-LayerFixture PuddingPlatform.Persistence '<PackageReference Include="Microsoft.EntityFrameworkCore.Sqlite" Version="10.0.0" />'
Test-LayerBuild restored-persistence PuddingPlatform.Persistence

# The in-memory pipeline state machine cannot see the store or the coordinator.
foreach ($upper in @('PuddingPlatform.Persistence', 'PuddingPlatform')) {
    Write-LayerFixture PuddingPipelineRouting ('<ProjectReference Include="../{0}/{0}.csproj" />' -f $upper)
    Test-LayerBuild "pipeline-state-$upper" PuddingPipelineRouting PUDDING002 "PuddingPipelineRouting|Project|$upper"
}
Write-LayerFixture PuddingPipelineRouting
Test-LayerBuild restored-pipeline-state PuddingPipelineRouting

# Platform HTTP can call the application, never the Host, peer APIs or persistence directly.
foreach ($target in @('PuddingHost', 'PuddingStudio.Api', 'PuddingPlatform.Persistence')) {
    Write-LayerFixture PuddingPlatform.Api ('<ProjectReference Include="../{0}/{0}.csproj" />' -f $target)
    Test-LayerBuild "platform-api-$target" PuddingPlatform.Api PUDDING002 "PuddingPlatform.Api|Project|$target"
}
Write-LayerFixture PuddingPlatform.Api
Write-LayerFixture PuddingPlatform '<ProjectReference Include="../PuddingPlatform.Api/PuddingPlatform.Api.csproj" />'
Test-LayerBuild platform-api-reverse PuddingPlatform PUDDING002 'PuddingPlatform|Project|PuddingPlatform.Api'
Write-LayerFixture PuddingPlatform
Write-LayerFixture PuddingPlatform.Api '<ProjectReference Include="../PuddingPlatform/PuddingPlatform.csproj" />' 'Microsoft.NET.Sdk.Web'
Test-LayerBuild restored-platform-api PuddingPlatform.Api

# Platform applications can consume execution contracts, never the concrete Runtime or each other.
Write-LayerFixture PuddingRuntime
Write-LayerFixture PuddingCore
foreach ($app in @('PuddingPlatform', 'PuddingPlatform.Maintenance', 'PuddingPlatform.Orchestration', 'PuddingPlatform.SubAgents', 'PuddingPlatform.ChannelTools')) {
    Write-LayerFixture $app '<ProjectReference Include="../PuddingRuntime/PuddingRuntime.csproj" />'
    Test-LayerBuild "$app-runtime" $app PUDDING002 "$app|Project|PuddingRuntime"
    Write-LayerFixture $app '<ProjectReference Include="../PuddingCore/PuddingCore.csproj" />'
    Test-LayerBuild "restored-$app-contracts" $app
}
Write-LayerFixture PuddingPlatform '<ProjectReference Include="../PuddingPlatform.SubAgents/PuddingPlatform.SubAgents.csproj" />'
Test-LayerBuild platform-peer PuddingPlatform PUDDING002 'PuddingPlatform|Project|PuddingPlatform.SubAgents'
Test-LayerBuild build-runtime PuddingRuntime
$runtimeDll = Get-ChildItem "$run/out/bin/PuddingRuntime" -Recurse -Filter PuddingRuntime.dll | Select-Object -First 1
Write-LayerFixture PuddingPlatform ('<Reference Include="PuddingRuntime"><HintPath>' + $runtimeDll.FullName + '</HintPath></Reference>')
Test-LayerBuild platform-runtime-closure PuddingPlatform PUDDING003 'PuddingPlatform|TransitiveProject|PuddingRuntime'
Write-LayerFixture PuddingPlatform

Write-LayerFixture Unregistered
Test-LayerBuild missing-layer Unregistered PUDDING002 'Unregistered'

# A project cannot grant itself an exception outside the shared table.
Write-LayerFixture PuddingGrep '<LayerGateExemptions Include="PuddingGrep|Project|PuddingGateway" /><ProjectReference Include="../PuddingGateway/PuddingGateway.csproj" />'
Test-LayerBuild local-exemption PuddingGrep PUDDING002 'PuddingGrep|Project|PuddingGateway'
Write-LayerFixture PuddingGrep
Test-LayerBuild restored-exemption PuddingGrep
Write-Output "RESULT: $script:passed passed. Logs in $run"
