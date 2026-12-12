@{
    RootModule             = 'Multiplex.Sites.Pushover.PowerShell.dll'
    ModuleVersion          = '0.1.0'
    GUID                   = '3f8a6d21-5c7e-4b90-a1d4-7e2b9c6f0a58'
    Author                 = 'Mark Michaelis'
    CompanyName            = 'IntelliTect'
    Copyright              = '(c) Mark Michaelis. All rights reserved.'
    Description            = 'Sets up a Pushover account from PowerShell, over pushover.net''s own account pages (direct HTTPS, no browser): sign in, list devices and applications, register a desktop device, create an application.'
    PowerShellVersion      = '7.5'
    DotNetFrameworkVersion = '10.0'
    CompatiblePSEditions   = @('Core')
    CmdletsToExport        = @(
        'Connect-Pushover',
        'Get-PushoverApplication',
        'Get-PushoverDevice',
        'New-PushoverApplication',
        'Register-PushoverDevice'
    )
    FunctionsToExport      = @()
    AliasesToExport        = @()
    VariablesToExport      = @()
    PrivateData            = @{
        PSData = @{
            Tags       = @('Pushover', 'Notifications', 'Multiplex')
            ProjectUri = 'https://github.com/IntelliTect-dev/Multiplex/tree/main/services/Pushover'
        }
    }
}
