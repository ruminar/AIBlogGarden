function Write-UpdateJson {
    param([string]$Path, $Value)
    [IO.File]::WriteAllText($Path, (ConvertTo-Json -InputObject $Value -Depth 8 -Compress), [Text.UTF8Encoding]::new($false))
}

function Get-Sha256Hex {
    param([byte[]]$Bytes)
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $hash = $sha.ComputeHash($Bytes)
        return ([BitConverter]::ToString($hash) -replace '-', '').ToLowerInvariant()
    }
    finally {
        $sha.Dispose()
    }
}

function Get-UpdateSigning {
    param(
        [string[]]$Signers,
        [string[]]$AdditionalKeys,
        [string]$Pfx,
        [securestring]$PfxPassword,
        [string]$Workspace
    )

    $certificates = [System.Collections.Generic.List[System.Security.Cryptography.X509Certificates.X509Certificate2]]::new()
    $keys = @()
    $publicKeys = [ordered]@{}
    $store = [System.Security.Cryptography.X509Certificates.X509Store]::new('My', 'CurrentUser')
    try {
        $signerCertificates = @()
        if ($Pfx) {
            $path = (Resolve-Path -LiteralPath $Pfx).Path
            if ($path.StartsWith($Workspace.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
                throw 'テスト署名用 PFX ファイルはワークスペース外に配置してください。'
            }
            $password = if ($PfxPassword) { [pscredential]::new('test', $PfxPassword).GetNetworkCredential().Password } else { $null }
            if ($PSVersionTable.PSVersion.Major -ge 7) {
                $cert = [System.Security.Cryptography.X509Certificates.X509CertificateLoader]::LoadPkcs12FromFile(
                    $path, $password, [System.Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet)
            }
            else {
                $cert = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new(
                    $path, $password, [System.Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet)
            }
            $signerCertificates += $cert
            $certificates.Add($cert)
        }

        if ($Signers -or $AdditionalKeys) {
            $store.Open([System.Security.Cryptography.X509Certificates.OpenFlags]::ReadOnly)
            foreach ($thumbprint in (@($Signers) + @($AdditionalKeys) | Where-Object { $_ } | Select-Object -Unique)) {
                $found = $store.Certificates.Find('FindByThumbprint', $thumbprint, $false)
                if ($found.Count -ne 1) {
                    throw "指定された署名証明書 ($thumbprint) が CurrentUser\My ストアで見つかりませんでした。"
                }
                $certificates.Add($found[0])
                if ($thumbprint -in $Signers) {
                    $signerCertificates += $found[0]
                }
            }
        }

        if (!$signerCertificates) {
            throw 'CurrentUser\My の証明書サムプリントを -SigningCertificate で指定してください（作成には scripts\new-signing-cert.ps1 を利用できます）。'
        }

        foreach ($cert in $certificates) {
            $rsaPublic = [System.Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPublicKey($cert)
            if (!$rsaPublic) {
                throw 'RSA 証明書が必要です。'
            }
            try {
                if ($rsaPublic.KeySize -lt 2048) {
                    throw '2048ビット以上の RSA 公開鍵が必要です。'
                }
                $publicKey = $rsaPublic.ExportSubjectPublicKeyInfo()
                $keyId = Get-Sha256Hex $publicKey
                $publicKeys[$keyId] = [Convert]::ToBase64String($publicKey)
            }
            finally {
                $rsaPublic.Dispose()
            }

            if ($cert -in $signerCertificates) {
                $rsaPrivate = [System.Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
                if (!$rsaPrivate) {
                    throw '署名証明書から秘密鍵へアクセスできません。'
                }
                $keys += [pscustomobject]@{ Id = $keyId; Rsa = $rsaPrivate }
            }
        }

        if ($keys.Count -gt 8) {
            throw '署名証明書は最大8件までです。'
        }

        return @{ Keys = $keys; PublicKeys = $publicKeys; Certificates = $certificates }
    }
    catch {
        $keys | ForEach-Object { $_.Rsa.Dispose() }
        $certificates | ForEach-Object { $_.Dispose() }
        throw
    }
    finally {
        $store.Dispose()
    }
}

function Write-SignedUpdate {
    param(
        [string]$Destination,
        [string]$Zip,
        [string]$Version,
        [string]$ProfilePath,
        $Signing,
        [string]$VerificationAssembly
    )

    $configuration = Get-Content -LiteralPath $ProfilePath -Raw | ConvertFrom-Json
    $manifestPath = Join-Path $Destination 'update-manifest.json'
    $signaturesPath = Join-Path $Destination 'update-signatures.json'
    $zipItem = Get-Item -LiteralPath $Zip
    $zipHash = (Get-FileHash -LiteralPath $Zip -Algorithm SHA256).Hash.ToLowerInvariant()

    Write-UpdateJson $manifestPath ([ordered]@{
        product    = 'AIBlogGarden'
        repository = $configuration.repository
        version    = $Version
        runtime    = 'win-x64'
        asset      = $zipItem.Name
        size       = $zipItem.Length
        sha256     = $zipHash
    })

    [byte[]]$manifest = [IO.File]::ReadAllBytes($manifestPath)
    $proofs = @($Signing.Keys | ForEach-Object {
        $signature = $_.Rsa.SignData(
            $manifest,
            [Security.Cryptography.HashAlgorithmName]::SHA256,
            [Security.Cryptography.RSASignaturePadding]::Pss)
        [ordered]@{ key = $_.Id; signature = [Convert]::ToBase64String($signature) }
    })
    Write-UpdateJson $signaturesPath $proofs

    if ($PSVersionTable.PSVersion.Major -ge 7) {
        $context = [Runtime.Loader.AssemblyLoadContext]::new('AIBlogGarden release validation', $true)
        try {
            $input = [IO.MemoryStream]::new([IO.File]::ReadAllBytes($VerificationAssembly))
            try { $assembly = $context.LoadFromStream($input) }
            finally { $input.Dispose() }

            $packageType = $assembly.GetType('AIBlogGarden.Update.UpdatePackage', $true)
            $options = $packageType.GetProperty('Json').GetValue($null)
            $profile = [Text.Json.JsonSerializer]::Deserialize(
                [IO.File]::ReadAllText($ProfilePath),
                $assembly.GetType('AIBlogGarden.Update.UpdateProfile', $true),
                $options)
            $check = $packageType.GetMethod('ReadManifest').Invoke($null, @(
                $manifest, [IO.File]::ReadAllBytes($signaturesPath), $profile, $Version
            ))
            $stream = [IO.File]::OpenRead($Zip)
            try { $packageType.GetMethod('VerifyZip').Invoke($null, @($stream, $check)) }
            finally { $stream.Dispose() }
        }
        finally {
            $context.Unload()
        }
    }
    else {
        # Fallback direct RSA-PSS verification on Windows PowerShell 5.1
        $verifiedAny = $false
        foreach ($proof in $proofs) {
            $pubB64 = $configuration.publicKeys.$($proof.key)
            if (-not $pubB64) { continue }
            $rsa = [Security.Cryptography.RSA]::Create()
            try {
                $pubBytes = [Convert]::FromBase64String($pubB64)
                $consumed = 0
                $rsa.ImportSubjectPublicKeyInfo($pubBytes, [ref]$consumed)
                if ($rsa.VerifyData($manifest, [Convert]::FromBase64String($proof.signature),
                    [Security.Cryptography.HashAlgorithmName]::SHA256,
                    [Security.Cryptography.RSASignaturePadding]::Pss)) {
                    $verifiedAny = $true
                    break
                }
            }
            finally {
                $rsa.Dispose()
            }
        }
        if (-not $verifiedAny) {
            throw '生成した更新マニフェスト署名の再検証に失敗しました。'
        }
    }
}
