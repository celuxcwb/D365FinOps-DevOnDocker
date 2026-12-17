[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^D365Exp_[A-Za-z0-9_]+$')][string]$Database,
    # PNG or JPEG shown at the top of the dashboard (wide strip, e.g. 2000x300).
    [Parameter(Mandatory)][string]$ImagePath,
    # Legal entity (DataAreaId) whose dashboard shows the banner.
    [ValidatePattern('^[A-Za-z0-9]{1,4}$')][string]$Company = 'dat',
    [string]$SqlServer = 'localhost'
)
# Sets the dashboard banner of a legal entity, exactly as Organization administration > Legal entities >
# Dashboard image > Banner does: the image goes into CompanyImage (ImageType = DashboardBanner) and the company's
# party record gets DashboardImageType = Banner (see DefaultDashboard.loadCompanyImage). Run it while the AOS is
# stopped or before first use (the AOS caches these records). Only D365Exp_* databases are touched.
$ErrorActionPreference = 'Stop'

$bytes = [IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $ImagePath).Path)
$isPng = $bytes.Length -gt 8 -and $bytes[0] -eq 0x89 -and $bytes[1] -eq 0x50 -and $bytes[2] -eq 0x4E -and $bytes[3] -eq 0x47
$isJpg = $bytes.Length -gt 3 -and $bytes[0] -eq 0xFF -and $bytes[1] -eq 0xD8
if (-not ($isPng -or $isJpg)) { throw "$ImagePath is not a PNG or JPEG image." }
if ($bytes.Length -gt 4MB) { throw "$ImagePath is larger than 4 MB." }

# X++ container holding one binary value: 07 FD | 30 | length (UInt32 LE) | bytes | FF
$blob = New-Object byte[] ($bytes.Length + 8)
$blob[0] = 0x07; $blob[1] = 0xFD; $blob[2] = 0x30
[BitConverter]::GetBytes([uint32]$bytes.Length).CopyTo($blob, 3)
[Array]::Copy($bytes, 0, $blob, 7, $bytes.Length)
$blob[$blob.Length - 1] = 0xFF
$hex = [BitConverter]::ToString($blob).Replace('-', '')

$company = $Company.ToLowerInvariant()
$sql = @"
SET NOCOUNT ON; SET XACT_ABORT ON; SET QUOTED_IDENTIFIER ON; SET ANSI_NULLS ON; SET ANSI_PADDING ON; SET ANSI_WARNINGS ON; SET CONCAT_NULL_YIELDS_NULL ON; SET ARITHABORT ON;
DECLARE @infoTable int = (SELECT ID FROM TABLEIDTABLE WHERE NAME = N'CompanyInfo');
DECLARE @imageTable int = (SELECT ID FROM TABLEIDTABLE WHERE NAME = N'CompanyImage');
DECLARE @party bigint, @partition bigint;
SELECT @party = RECID, @partition = PARTITION FROM DIRPARTYTABLE WHERE INSTANCERELATIONTYPE = @infoTable AND DATAAREA = N'$company';
IF @party IS NULL BEGIN RAISERROR('Legal entity $company not found.', 16, 1); RETURN; END
DECLARE @img varbinary(max) = 0x$hex;
BEGIN TRAN;
IF EXISTS (SELECT 1 FROM COMPANYIMAGE WHERE REFTABLEID = @infoTable AND REFRECID = @party AND IMAGETYPE = 1 AND PARTITION = @partition)
    UPDATE COMPANYIMAGE SET IMAGE = @img, HASIMAGE = 1, RECVERSION = RECVERSION + 1
    WHERE REFTABLEID = @infoTable AND REFRECID = @party AND IMAGETYPE = 1 AND PARTITION = @partition;
ELSE BEGIN
    DECLARE @recId bigint, @seq nvarchar(200) = N'SELECT @r = NEXT VALUE FOR SEQ_' + CAST(@imageTable AS nvarchar(10));
    EXEC sp_executesql @seq, N'@r bigint OUTPUT', @r = @recId OUTPUT;
    INSERT COMPANYIMAGE (HASIMAGE, IMAGE, REFCOMPANYID, REFRECID, REFTABLEID, IMAGETYPE, DATAAREAID, PARTITION, RECID, RECVERSION)
    VALUES (1, @img, N'$company', @party, @infoTable, 1, N'$company', @partition, @recId, 1);
END
UPDATE DIRPARTYTABLE SET DASHBOARDIMAGETYPE = 2, RECVERSION = RECVERSION + 1 WHERE RECID = @party;
COMMIT;
SELECT CAST(DATALENGTH(IMAGE) AS varchar(20)) FROM COMPANYIMAGE WHERE REFTABLEID = @infoTable AND REFRECID = @party AND IMAGETYPE = 1;
"@
$file = Join-Path ([IO.Path]::GetTempPath()) "d365fo-banner-$([guid]::NewGuid().ToString('N')).sql"
[IO.File]::WriteAllText($file, $sql, (New-Object Text.UTF8Encoding $false))
try {
    $out = & sqlcmd -S $SqlServer -E -b -h -1 -W -d $Database -i $file 2>&1
    if ($LASTEXITCODE -ne 0) { throw "Banner update failed: $($out -join ' ')" }
} finally { Remove-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue }
$stored = [long](@($out | Where-Object { $_ -match '^\d+$' })[0])
if ($stored -ne $blob.Length) { throw "Banner stored with $stored bytes, expected $($blob.Length)." }
[pscustomobject]@{ Database = $Database; Company = $company; Bytes = $bytes.Length; Format = $(if ($isPng) { 'png' } else { 'jpeg' }) }
