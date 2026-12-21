@{
    RootModule             = 'Multiplex.Sites.Grammarly.PowerShell.dll'
    ModuleVersion          = '0.1.0'
    GUID                   = 'e50ccdc0-5ec9-4695-8e39-2a0f67610434'
    Author                 = 'Mark Michaelis'
    CompanyName            = 'IntelliTect'
    Copyright              = '(c) Mark Michaelis. All rights reserved.'
    Description            = 'Checks text with Grammarly as a guest, from PowerShell, and applies its corrections. No Grammarly account is used; the text is sent to Grammarly to be checked.'
    PowerShellVersion      = '7.6'
    DotNetFrameworkVersion = '10.0'
    CompatiblePSEditions   = @('Core')
    FormatsToProcess       = @('Grammarly.Format.ps1xml')
    CmdletsToExport        = @(
        'Get-GrammarlySuggestion',
        'Repair-GrammarlyText'
    )
    FunctionsToExport      = @()
    AliasesToExport        = @()
    VariablesToExport      = @()
    PrivateData            = @{
        PSData = @{
            Tags       = @('Grammarly', 'Writing', 'Multiplex')
            ProjectUri = 'https://github.com/IntelliTect-dev/Multiplex/tree/main/services/Grammarly'
        }
    }
}
