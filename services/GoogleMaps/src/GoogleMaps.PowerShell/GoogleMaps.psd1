@{
    RootModule             = 'Multiplex.Sites.GoogleMaps.PowerShell.dll'
    ModuleVersion          = '0.1.0'
    GUID                   = '3a4f55b3-69ef-4867-bbfa-0294534c7530'
    Author                 = 'Mark Michaelis'
    CompanyName            = 'IntelliTect'
    Copyright              = '(c) Mark Michaelis. All rights reserved.'
    Description            = 'Searches Google Maps from PowerShell, signed out: places, reviews, directions, hotels with prices by vendor, highly rated restaurants and things to do. No Google account is used.'
    PowerShellVersion      = '7.6'
    CompatiblePSEditions   = @('Core')
    FormatsToProcess       = @('GoogleMaps.Format.ps1xml')
    CmdletsToExport        = @(
        'Find-GoogleMapsHotel',
        'Find-GoogleMapsPlace',
        'Find-GoogleMapsRestaurant',
        'Find-GoogleMapsThingToDo',
        'Get-GoogleMapsDirections',
        'Get-GoogleMapsHotelPrice',
        'Get-GoogleMapsPlace',
        'Get-GoogleMapsReview'
    )
    FunctionsToExport      = @()
    AliasesToExport        = @()
    VariablesToExport      = @()
    PrivateData            = @{
        PSData = @{
            Tags       = @('GoogleMaps', 'Maps', 'Travel', 'Multiplex')
            ProjectUri = 'https://github.com/IntelliTect-dev/Multiplex/tree/main/services/GoogleMaps'
        }
    }
}
