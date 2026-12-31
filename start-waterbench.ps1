# Run only with loads isolated. Saves non-secret startup paths, not credentials.
param([string]$SettingsPath,[string]$CertificatePath,[string]$KioskAddress,[string]$MasterHardwareId,[string]$SlaveHardwareId,[switch]$Production,[guid]$BackendStationId,[switch]$EnableWebControl,[switch]$RequireScheduleApproval,[switch]$LocalTwin,[switch]$SyncSensorDisplay,[switch]$LocalApi,[switch]$SyncCameraStatus)
$ErrorActionPreference='Stop'
if($SyncSensorDisplay -and ($Production -or !$BackendStationId -or $BackendStationId -eq [guid]::Empty)){
    throw 'Read-only sensor display requires a station ID and cannot run with Production.'
}
if($LocalApi -and !$SyncSensorDisplay){throw 'LocalApi requires SyncSensorDisplay.'}
if($SyncCameraStatus -and !$SyncSensorDisplay){throw 'SyncCameraStatus requires read-only SyncSensorDisplay.'}
if($EnableWebControl -and (!$Production -or $BackendStationId -eq [guid]::Empty)){throw 'EnableWebControl requires Production and an explicit BackendStationId.'}
if($RequireScheduleApproval -and !$Production){throw 'RequireScheduleApproval requires Production.'}
Set-Location $PSScriptRoot
$profilePath=Join-Path $PSScriptRoot 'waterbench-start.local.json'
if(Test-Path $profilePath){
    $saved=Get-Content $profilePath -Raw | ConvertFrom-Json
    if(!$SettingsPath){$SettingsPath=$saved.settingsPath}
    if(!$CertificatePath){$CertificatePath=$saved.certificatePath}
    if(!$KioskAddress){$KioskAddress=$saved.kioskAddress}
    if(!$MasterHardwareId){$MasterHardwareId=$saved.masterHardwareId}
    if(!$SlaveHardwareId){$SlaveHardwareId=$saved.slaveHardwareId}
}
if(!$SettingsPath -or !$CertificatePath -or !$KioskAddress){throw 'Specify SettingsPath, CertificatePath and KioskAddress on first run.'}
if($MasterHardwareId -cnotmatch '^[0-9a-f]{12}$' -or $SlaveHardwareId -cnotmatch '^[0-9a-f]{12}$' -or $MasterHardwareId -eq $SlaveHardwareId){throw 'Specify distinct lower-case 12-hex board IDs.'}
if(!(Get-NetIPAddress -AddressFamily IPv4 | Where-Object IPAddress -eq $KioskAddress)){throw 'Configured kiosk address is not assigned to this PC. Check DHCP and certificate before starting.'}
$SettingsPath=(Resolve-Path $SettingsPath).Path
$CertificatePath=(Resolve-Path $CertificatePath).Path
$c=Get-Content $SettingsPath -Raw | ConvertFrom-Json
if($c.master -notmatch '^[0-9a-fA-F]{64}$' -or $c.slave -notmatch '^[0-9a-fA-F]{64}$' -or $c.master -eq $c.slave -or ([string]$c.operator).Length -lt 32 -or !$c.password){throw 'Invalid local commissioning credentials.'}
$p=ConvertTo-SecureString $c.password -AsPlainText -Force
$cert=(Get-PfxData -FilePath $CertificatePath -Password $p).EndEntityCertificates | Select-Object -First 1
if(!$cert -or $cert.NotBefore -gt (Get-Date) -or $cert.NotAfter -lt (Get-Date)){throw 'Certificate is missing or outside its validity period.'}
$san=($cert.Extensions | Where-Object {$_.Oid.Value -eq '2.5.29.17'} | ForEach-Object {$_.Format($true)}) -join ' '
if($san -notmatch ('(?<![0-9.])'+[regex]::Escape($KioskAddress)+'(?![0-9.])')){throw 'Certificate SAN does not contain the kiosk address.'}
@{settingsPath=$SettingsPath;certificatePath=$CertificatePath;kioskAddress=$KioskAddress;masterHardwareId=$MasterHardwareId;slaveHardwareId=$SlaveHardwareId} | ConvertTo-Json | Set-Content $profilePath
$env:WaterBench__Enabled='true'
$env:WaterBench__EnableCameraHealthSync=$SyncCameraStatus.IsPresent.ToString()
$env:WaterBench__EnableLocalTwin=$LocalTwin.IsPresent.ToString()
$env:WaterBench__WifiListenAddress=$KioskAddress
$env:WaterBench__WifiPort='8096'
$env:WaterBench__MasterHardwareId=$MasterHardwareId
$env:WaterBench__SlaveHardwareId=$SlaveHardwareId
$env:WaterBench__WifiCertificatePath=$CertificatePath
$env:WaterBench__WifiCertificatePassword=$c.password
$env:WaterBench__WifiMasterKey=$c.master
$env:WaterBench__WifiSlaveKey=$c.slave
$env:WaterBench__LocalOperatorKey=$c.operator
$env:WaterBench__EvidenceDirectory=Join-Path (Split-Path $SettingsPath) 'water-bench-spool'
foreach($name in @('SensorDiagnosticsOnly','EnableSensorDiagnosticSync','EnableSupervisedControl','EnableBackendControl','UseBackendSchedule','EnableBatchSync','EnableMediaSync','EnableNh3EvidenceSync')){[Environment]::SetEnvironmentVariable('WaterBench__'+$name,'false','Process')}
if($Production){
    $env:WaterBench__EnableSupervisedControl='true'
    $env:WaterBench__AutoDispatchSchedule='true'
    if($RequireScheduleApproval){$env:WaterBench__AutoDispatchSchedule='false'}
    if($null -ne $BackendStationId -and $BackendStationId -ne [guid]::Empty){
        $env:WaterBench__BackendStationId=$BackendStationId.ToString()
        $env:WaterBench__UseBackendSchedule='true'
        $env:WaterBench__EnableBatchSync='true'
        $env:WaterBench__EnableMediaSync='true'
        $env:WaterBench__EnableNh3EvidenceSync='true'
        if($EnableWebControl){$env:WaterBench__EnableBackendControl='true'}
    }
}else{$env:WaterBench__AutoDispatchSchedule='false'}
if($SyncSensorDisplay){
    $env:WaterBench__BackendStationId=$BackendStationId.ToString()
    $env:WaterBench__EnableSensorDiagnosticSync='true'
}
$httpsNames=@('EdgeGateway__BackendUrl','Kestrel__Endpoints__Http__Url','Kestrel__Endpoints__Https__Url','Kestrel__Endpoints__Https__Certificate__Path','Kestrel__Endpoints__Https__Certificate__Password')
$previous=@{}
foreach($name in $httpsNames){$previous[$name]=[Environment]::GetEnvironmentVariable($name,'Process')}
$env:Kestrel__Endpoints__Http__Url='http://0.0.0.0:8090'
$env:Kestrel__Endpoints__Https__Url="https://${KioskAddress}:8443"
$env:Kestrel__Endpoints__Https__Certificate__Path=$CertificatePath
$env:Kestrel__Endpoints__Https__Certificate__Password=$c.password
try {
    if($LocalApi){
        $env:EdgeGateway__BackendUrl='http://127.0.0.1:5080'
        $env:Kestrel__Endpoints__Http__Url='http://127.0.0.1:8090'
        & dotnet run --no-launch-profile
    }else{ & (Join-Path $PSScriptRoot 'start-kiosk.bat') }
}
finally { foreach($name in $httpsNames){[Environment]::SetEnvironmentVariable($name,$previous[$name],'Process')}; foreach($name in @('WifiCertificatePassword','WifiMasterKey','WifiSlaveKey','LocalOperatorKey')){[Environment]::SetEnvironmentVariable('WaterBench__'+$name,$null,'Process')} }
