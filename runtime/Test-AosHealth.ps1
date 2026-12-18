[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
try {
    # Batch is not part of health: on a new instance it stops until the sync updates the schema ("Invalid column
    # name"), and the sync only runs once the container is healthy. The runtime restarts it (Initialize-AosRuntime).
    foreach ($name in 'WAS','W3SVC') {
        $svc = Get-Service -Name $name
        if ($svc.Status -ne 'Running') { throw "Service unavailable: $name" }
    }
    foreach ($port in 10000,10001,10002) {
        $tcp = New-Object Net.Sockets.TcpClient
        try { $task=$tcp.ConnectAsync('127.0.0.1',$port); if (-not $task.Wait(2000) -or -not $tcp.Connected) { throw 'Storage unavailable' } }
        finally { $tcp.Dispose() }
    }
    $request = [Net.HttpWebRequest]::Create('https://127.0.0.1/')
    $request.Host = $env:D365_AOS_HOSTNAME
    $request.ServerCertificateValidationCallback = { $true }
    $request.AllowAutoRedirect = $false
    $request.Timeout = 10000
    $response = $request.GetResponse()
    try {
        $code=[int]$response.StatusCode
        if ($code -notin 200,302) { throw "AOS HTTP status $code" }
        if ($code -eq 302) {
            $location=[uri]$response.Headers['Location']
            if ($location.Scheme -ne 'https' -or $location.Host -notin 'login.windows.net','login.microsoftonline.com') { throw 'Unexpected AOS redirect' }
        }
    } finally { $response.Close() }
    $secret = Get-Content C:\D365Secrets\sql.json -Raw | ConvertFrom-Json
    $builder = New-Object Data.SqlClient.SqlConnectionStringBuilder
    $builder['Data Source']=$secret.Server; $builder['Initial Catalog']=$secret.Database
    $builder['User ID']=$secret.Login; $builder['Password']=$secret.Password; $builder['Connect Timeout']=3
    $connection=New-Object Data.SqlClient.SqlConnection $builder.ConnectionString
    try { $connection.Open(); $command=$connection.CreateCommand();$command.CommandText='SELECT 1';$command.CommandTimeout=3; if ($command.ExecuteScalar() -ne 1) { throw 'SQL health check failed' } }
    finally { $connection.Dispose() }
    Write-Output 'Ready: services, AOS response, storage TCP and SQL SELECT 1. Functional qualification is separate.'
    exit 0
} catch {
    # Exception text from SQL/config may include private connection details.
    Write-Output 'AOS health check failed; inspect private instance logs.'
    exit 1
}
