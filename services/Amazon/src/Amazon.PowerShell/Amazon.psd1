@{
    RootModule             = 'Multiplex.Sites.Amazon.PowerShell.dll'
    ModuleVersion          = '0.1.0'
    GUID                   = 'f7f4f855-ebde-42c6-a60d-523a7e532959'
    Author                 = 'Mark Michaelis'
    CompanyName            = 'IntelliTect'
    Copyright              = '(c) Mark Michaelis. All rights reserved.'
    Description            = 'Searches amazon.com and reads its product pages from PowerShell, signed out, as any visitor would. Changes nothing on Amazon.'
    PowerShellVersion      = '7.6'
    DotNetFrameworkVersion = '10.0'
    CompatiblePSEditions   = @('Core')
    FormatsToProcess       = @('Amazon.Format.ps1xml')
    CmdletsToExport        = @(
        'Find-AmazonProduct',
        'Get-AmazonProduct',
        'Get-AmazonSearchFilter'
    )
    FunctionsToExport      = @()
    AliasesToExport        = @()
    VariablesToExport      = @()
    PrivateData            = @{
        PSData = @{
            Tags       = @('Amazon', 'Shopping', 'Multiplex')
            ProjectUri = 'https://github.com/IntelliTect-dev/Multiplex/tree/main/services/Amazon'
        }
    }
}
