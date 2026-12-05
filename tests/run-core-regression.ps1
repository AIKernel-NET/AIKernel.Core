[CmdletBinding()]
param(
    [string]$Dotnet = 'dotnet',
    [string]$ContractsRoot = (Join-Path $PSScriptRoot '../../AIKernel.NET/src'),
    [string]$ResultsDirectory = (Join-Path $PSScriptRoot '../artifacts/test-results/core')
)
# Use identical development contracts for graph restore, compile and test.
if (!(Test-Path (Join-Path $ContractsRoot 'AIKernel.Abstractions/AIKernel.Abstractions.csproj'))) {
    throw 'Specify the AIKernel.NET development src directory with -ContractsRoot.'
}
& $Dotnet test (Join-Path $PSScriptRoot '../AIKernel.Core.slnx') -c Release '-p:UseAIKernelContractSource=true' '-p:ShouldUnsetParentConfigurationAndPlatform=false' '-p:GeneratePackageOnBuild=false' `
    "-p:AIKernelContractSourceRoot=$ContractsRoot" --logger trx --results-directory $ResultsDirectory
exit $LASTEXITCODE
