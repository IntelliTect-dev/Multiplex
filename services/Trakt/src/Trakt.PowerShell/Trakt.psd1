@{
    RootModule             = 'Multiplex.Sites.Trakt.PowerShell.dll'
    ModuleVersion          = '0.2.0'
    GUID                   = '5c0d4aee-57f2-46a0-964e-25d85f092e48'
    Author                 = 'Mark Michaelis'
    CompanyName            = 'IntelliTect'
    Copyright              = '(c) Mark Michaelis. All rights reserved.'
    Description            = 'Reads a Trakt account from PowerShell over Trakt''s public API v2: what the person watched and rated, their favorites, watchlist and lists, what to watch next, and Trakt''s catalogue. It can also mark a title watched, rate it, and change the watchlist.'
    PowerShellVersion      = '7.6'
    DotNetFrameworkVersion = '10.0'
    CompatiblePSEditions   = @('Core')
    FormatsToProcess       = @('Trakt.Format.ps1xml')
    CmdletsToExport        = @(
        'Add-TraktWatched',
        'Add-TraktWatchlistItem',
        'Connect-Trakt',
        'Disconnect-Trakt',
        'Find-TraktTitle',
        'Get-TraktAccount',
        'Get-TraktCatalog',
        'Get-TraktFavorite',
        'Get-TraktGenre',
        'Get-TraktGenreRating',
        'Get-TraktList',
        'Get-TraktListItem',
        'Get-TraktNextToWatch',
        'Get-TraktRating',
        'Get-TraktRecommendation',
        'Get-TraktTitle',
        'Get-TraktWatched',
        'Get-TraktWatchlist',
        'Remove-TraktWatchlistItem',
        'Set-TraktRating'
    )
    FunctionsToExport      = @()
    AliasesToExport        = @()
    VariablesToExport      = @()
    PrivateData            = @{
        PSData = @{
            Tags       = @('Trakt', 'Movies', 'TV', 'Multiplex')
            ProjectUri = 'https://github.com/IntelliTect-dev/Multiplex/tree/main/services/Trakt'
        }
    }
}
