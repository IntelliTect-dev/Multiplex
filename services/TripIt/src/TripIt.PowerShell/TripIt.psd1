@{
    RootModule          = 'TripIt.PowerShell.dll'
    ModuleVersion       = '0.4.0'
    GUID                = 'd7e1a0a6-9b4a-4b1b-9a30-5d6e3c2c1d2e'
    Author              = 'Mark Michaelis'
    CompanyName         = 'IntelliTect'
    Copyright           = '(c) Mark Michaelis. All rights reserved.'
    Description         = 'PowerShell cmdlets for the TripIt web SPA backend (TripItEx).'
    PowerShellVersion   = '7.6'
    DotNetFrameworkVersion = '10.0'
    CompatiblePSEditions = @('Core')
    CmdletsToExport     = @(
        'Connect-TripIt',
        'Get-TripItProfile',
        'Get-TripItTrip',
        'Get-TripItItinerary',
        'Get-TripItObject',
        'Search-TripItTrip',
        'Find-TripItReference',
        'New-TripItTrip',
        'Set-TripItTrip',
        'Remove-TripItTrip',
        'New-TripItPlan',
        'Set-TripItPlan',
        'Remove-TripItPlan',
        'Move-TripItPlan',
        'Move-TripItMisfiledPlan',
        'Get-TripItPlanSchema',
        'Merge-TripItTrip',
        'Get-TripItParticipant',
        'Add-TripItParticipant',
        'Set-TripItParticipant',
        'Remove-TripItParticipant',
        'Get-TripItTravelerProfile',
        'Get-TripItProAlert',
        'Get-TripItPurchasedProduct',
        'Get-TripItAppConfig',
        'Get-TripItGtmData',
        'Invoke-TripItRaw',
        'Sync-TripItSecretToGitHub'
    )
    FunctionsToExport   = @()
    AliasesToExport     = @()
    VariablesToExport   = @()
    PrivateData = @{
        PSData = @{
            Tags         = @('TripIt', 'Travel', 'API')
            ProjectUri   = 'https://github.com/IntelliTect-dev/Multiplex/tree/main/services/TripIt'
        }
    }
}
