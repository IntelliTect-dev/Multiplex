@{
    RootModule             = 'Multiplex.Sites.WhatsApp.PowerShell.dll'
    ModuleVersion          = '0.1.0'
    GUID                   = '28c73d4e-e800-4e9c-902d-36fd4d8a9a95'
    Author                 = 'Mark Michaelis'
    CompanyName            = 'IntelliTect'
    Copyright              = '(c) Mark Michaelis. All rights reserved.'
    Description            = 'Reads and searches your WhatsApp chats from PowerShell, saves their photos, voice messages and files, and sends text messages. It uses WhatsApp Web in a browser of its own.'
    PowerShellVersion      = '7.6'
    DotNetFrameworkVersion = '10.0'
    CompatiblePSEditions   = @('Core')
    FormatsToProcess       = @('WhatsApp.Format.ps1xml')
    CmdletsToExport        = @(
        'Connect-WhatsApp',
        'Disconnect-WhatsApp',
        'Find-WhatsAppMessage',
        'Get-WhatsAppChat',
        'Get-WhatsAppMessage',
        'Save-WhatsAppMedia',
        'Send-WhatsAppMessage'
    )
    FunctionsToExport      = @()
    AliasesToExport        = @()
    VariablesToExport      = @()
    PrivateData            = @{
        PSData = @{
            Tags       = @('WhatsApp', 'Messaging', 'Chat', 'Multiplex')
            ProjectUri = 'https://github.com/IntelliTect-dev/Multiplex/tree/main/services/WhatsApp'
        }
    }
}
