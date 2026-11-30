@{
    RootModule             = 'Multiplex.Sites.Delta.PowerShell.dll'
    ModuleVersion          = '0.1.0'
    GUID                   = '6c2f0b7e-91d4-4a3e-8f6b-2d7c5e1a9b34'
    Author                 = 'Mark Michaelis'
    CompanyName            = 'IntelliTect'
    Copyright              = '(c) Mark Michaelis. All rights reserved.'
    Description            = 'Delta Air Lines reimbursement requests from PowerShell, over delta.com''s own form endpoints (direct HTTP, no browser, no sign-in). Request-DeltaReimbursement files a real claim.'
    PowerShellVersion      = '7.5'
    DotNetFrameworkVersion = '10.0'
    CompatiblePSEditions   = @('Core')
    FormatsToProcess       = @('Delta.Format.ps1xml')
    CmdletsToExport        = @(
        'Find-DeltaTrip',
        'Get-DeltaReimbursementOption',
        'New-DeltaExpense',
        'Request-DeltaReimbursement'
    )
    FunctionsToExport      = @()
    AliasesToExport        = @()
    VariablesToExport      = @()
    PrivateData            = @{
        PSData = @{
            Tags       = @('Delta', 'Airline', 'Reimbursement', 'Travel', 'Multiplex')
            ProjectUri = 'https://github.com/IntelliTect-dev/Multiplex/tree/main/services/Delta'
        }
    }
}
