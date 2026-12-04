#Requires -Version 7.5
#Requires -Modules @{ ModuleName = 'Pester'; ModuleVersion = '5.0' }

# The Delta PowerShell module, built (dotnet build services/Delta/src/Delta.PowerShell) and imported. Nothing here
# reaches delta.com: the commands' client is pointed at an address that refuses connections.

BeforeAll {
    $psd1 = Get-ChildItem (Join-Path $PSScriptRoot '../../src/Delta.PowerShell/bin') -Recurse -Filter Delta.psd1 -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $psd1) { throw 'Build the module first: dotnet build services/Delta/src/Delta.PowerShell' }
    Import-Module $psd1.FullName -Force
    $module = Get-Module Delta

    # Any request the commands send goes to a closed port, so an attempt to reach Delta fails loudly.
    $nowhere = [Multiplex.Sites.Delta.DeltaClient]::new([Multiplex.Sites.Delta.DeltaClientOptions]@{
            BaseAddress = [Uri]'http://127.0.0.1:9/'; RequestTimeout = [TimeSpan]::FromSeconds(5) })
    $cmdlet = [Multiplex.Sites.Delta.PowerShell.DeltaCmdlet]
    $factory = $cmdlet.GetProperty('ClientFactory', [Reflection.BindingFlags]'NonPublic,Static')
    $factory.SetValue($null, [Func[Multiplex.Sites.Delta.DeltaClient]] { $nowhere }.GetNewClosure())

    $receipt = Join-Path $TestDrive 'hotel.pdf'
    [IO.File]::WriteAllText($receipt, '%PDF-1.4 invented receipt')
    $request = @{
        FirstName = 'Pat'; LastName = 'Doe'; Email = 'pat@example.com'; PhoneNumber = '2065550100'
        AddressLine1 = '1 Main St'; City = 'Seattle'; State = 'WA'; PostalCode = '98101'
        ConfirmationNumber = 'ABC123'; FlightDate = [datetime]'2026-05-01'; Origin = 'LAX'; Destination = 'SEA'; FlightNumber = '123'
    }
}

Describe 'Delta module' {
    It 'exports exactly its four commands' {
        $module.ExportedCmdlets.Keys | Sort-Object |
            Should -Be @('Find-DeltaTrip', 'Get-DeltaReimbursementOption', 'New-DeltaExpense', 'Request-DeltaReimbursement')
    }

    It 'ships the help MamlHelp generates from the shared descriptions' {
        $committed = Get-Content (Join-Path $PSScriptRoot '../../src/Delta.PowerShell/en-US/Multiplex.Sites.Delta.PowerShell.dll-Help.xml') -Raw
        $committed | Should -BeExactly ([Multiplex.Sites.Delta.PowerShell.MamlHelp]::Generate())
    }

    It 'says the same as the MCP tool about finding a trip' {
        (Get-Help Find-DeltaTrip).Description.Text | Should -Be ([Multiplex.Sites.Delta.DeltaDocs]::FindTrip)
    }

    It 'asks before filing: Request-DeltaReimbursement has a high confirm impact' {
        $info = (Get-Command Request-DeltaReimbursement).ImplementingType.GetCustomAttributes([System.Management.Automation.CmdletAttribute], $false)[0]
        $info.SupportsShouldProcess | Should -BeTrue
        $info.ConfirmImpact | Should -Be 'High'
    }
}

Describe 'New-DeltaExpense' {
    It 'reads the receipt file into the expense' {
        $e = New-DeltaExpense Hotel 189 -Path $receipt
        $e.Type | Should -Be 'Hotel'
        $e.Amount | Should -Be 189
        $e.Currency | Should -Be 'USD'
        $e.Receipt.FileName | Should -Be 'hotel.pdf'
        $e.Receipt.ContentType | Should -Be 'application/pdf'
        $e.Receipt.Content.Length | Should -Be 25
    }

    It 'writes an error for a missing file' {
        New-DeltaExpense Meal 10 -Path (Join-Path $TestDrive 'missing.pdf') -ErrorVariable err -ErrorAction SilentlyContinue | Should -BeNullOrEmpty
        $err[0].FullyQualifiedErrorId | Should -BeLike 'ReceiptNotFound*'
    }
}

Describe 'Request-DeltaReimbursement' {
    It '-WhatIf sends nothing' {
        $expense = New-DeltaExpense Hotel 189 -Path $receipt
        Request-DeltaReimbursement @request -Expense $expense -WhatIf -ErrorVariable err -ErrorAction SilentlyContinue | Should -BeNullOrEmpty
        $err | Should -BeNullOrEmpty
    }

    It 'refuses an invalid request before sending anything' {
        $expense = New-DeltaExpense Hotel 189 -Path $receipt
        Request-DeltaReimbursement @request -Expense $expense -Country CA -State 'Washington' -Confirm:$false -ErrorVariable err -ErrorAction SilentlyContinue
        $err[0].FullyQualifiedErrorId | Should -BeLike 'DeltaInvalidRequest*'
        $err[0].ErrorDetails.Message | Should -BeLike '*two-letter code*Nothing was sent to Delta*'
    }

    It 'with -Confirm:$false tries to file, and reports that nothing was filed when Delta cannot be reached' {
        $expense = New-DeltaExpense Hotel 189 -Path $receipt
        Request-DeltaReimbursement @request -Expense $expense -Confirm:$false -ErrorVariable err -ErrorAction SilentlyContinue
        $err[0].FullyQualifiedErrorId | Should -BeLike 'DeltaPrepareUploadFailed*'
        $err[0].Exception.Message | Should -BeLike '*Nothing was filed with Delta.*'
    }
}
