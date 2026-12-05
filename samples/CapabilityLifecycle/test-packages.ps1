[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$CandidateFeed,
    [Parameter(Mandatory)][string]$ExternalFeed,
    [Parameter(Mandatory)][string]$WorkDirectory,
    [string]$Dotnet = 'dotnet'
)
$ErrorActionPreference = 'Stop'
if (Test-Path $WorkDirectory) { throw 'Choose a new directory for the isolated consumer and its empty cache.' }
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$work = (New-Item -ItemType Directory -Path $WorkDirectory -ErrorAction Stop).FullName
function XmlPath([string]$path) { [Security.SecurityElement]::Escape((Resolve-Path $path).Path) }
$packages = Join-Path $work 'packages'
$config = Join-Path $work 'NuGet.Config'
$proj = Join-Path $work 'Consumer.csproj'
@"
<configuration>
  <packageSources><clear/><add key="candidate" value="$(XmlPath $CandidateFeed)"/><add key="external" value="$(XmlPath $ExternalFeed)"/></packageSources>
  <fallbackPackageFolders><clear/></fallbackPackageFolders>
  <packageSourceMapping>
    <packageSource key="candidate"><package pattern="AIKernel.*"/></packageSource>
    <packageSource key="external"><package pattern="*"/></packageSource>
  </packageSourceMapping>
</configuration>
"@ | Set-Content -LiteralPath $config -Encoding utf8
$tests = XmlPath "$root/tests/AIKernel.Core.CapabilityLifecycle.Tests"
$sample = XmlPath $PSScriptRoot
@"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net11.0</TargetFramework><EnableDefaultCompileItems>false</EnableDefaultCompileItems><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings><IsPackable>false</IsPackable></PropertyGroup>
  <ItemGroup>
    <PackageReference Include="AIKernel.Core.CapabilityLifecycle" Version="[0.4.0]" />
    <PackageReference Include="AIKernel.Contracts.SceneControl" Version="[0.4.0]" />
    <ProjectReference Include="$sample/SceneReference/SceneReference.csproj" />
    <ProjectReference Include="$sample/TextDigest/TextDigest.csproj" />
    <PackageReference Include="Microsoft.NET.Test.Sdk" Version="18.6.0" />
    <PackageReference Include="xunit.v3" Version="3.2.2" />
    <PackageReference Include="xunit.runner.visualstudio" Version="3.1.5" PrivateAssets="all" />
    <Compile Include="$tests/*.cs"/><Using Include="Xunit"/>
  </ItemGroup>
</Project>
"@ | Set-Content -LiteralPath $proj -Encoding utf8
# Every restore source is a local directory. Keep sample outputs isolated across simultaneous invocations.
$artifacts = "-p:ArtifactsPath=$(Join-Path $work 'build')"
& $Dotnet restore $proj --configfile $config --packages $packages --no-http-cache $artifacts '-p:RestoreFallbackFolders='
if ($LASTEXITCODE) { exit $LASTEXITCODE }
& $Dotnet test $proj -c Release --no-restore $artifacts --logger 'trx;LogFileName=consumer.trx' --results-directory $work
exit $LASTEXITCODE
