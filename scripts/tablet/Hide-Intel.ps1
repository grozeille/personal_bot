$out = 'C:\Users\mathi\hide-result.txt'
"start $((Get-Date).ToString('HH:mm:ss'))" | Out-File $out -Encoding ascii
try {
    $s = (New-Object -ComObject Microsoft.Update.Session).CreateUpdateSearcher()
    'scan...' | Out-File $out -Encoding ascii -Append
    $found = $s.Search('IsInstalled=0').Updates
    "trouves=$($found.Count)" | Out-File $out -Encoding ascii -Append
    $n = 0
    foreach ($u in $found) {
        if ($u.Title -like 'Intel*') { $u.IsHidden = $true; $n++ }
    }
    "hidden=$n" | Out-File $out -Encoding ascii -Append
}
catch {
    "ERREUR: $($_.Exception.Message)" | Out-File $out -Encoding ascii -Append
    exit 1
}
