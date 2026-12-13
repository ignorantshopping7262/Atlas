$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $publishArguments = @(
        'publish', 'Atlas/Atlas.csproj', '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true'
        '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true'
        '-p:EnableCompressionInSingleFile=true', '-o', 'artifacts/publish'
    )
    dotnet @publishArguments
    if ($LASTEXITCODE -ne 0) { throw 'Atlas publish failed.' }

    Compress-Archive -LiteralPath artifacts/publish/Atlas.exe -DestinationPath artifacts/Atlas-Windows-x64.zip -Force
}
finally {
    Pop-Location
}
