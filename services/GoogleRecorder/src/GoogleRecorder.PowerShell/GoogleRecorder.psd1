@{
    RootModule             = 'Multiplex.Sites.GoogleRecorder.PowerShell.dll'
    ModuleVersion          = '0.1.0'
    GUID                   = 'e28b6c28-47bf-4920-9f49-957b26fb7114'
    Author                 = 'Mark Michaelis'
    CompanyName            = 'IntelliTect'
    Copyright              = '(c) Mark Michaelis. All rights reserved.'
    Description            = 'Lists the recordings of a Google Recorder account (recorder.google.com) from PowerShell, and downloads their transcripts and audio.'
    PowerShellVersion      = '7.6'
    DotNetFrameworkVersion = '10.0'
    CompatiblePSEditions   = @('Core')
    FormatsToProcess       = @('GoogleRecorder.Format.ps1xml')
    CmdletsToExport        = @(
        'Connect-GoogleRecorder',
        'Disconnect-GoogleRecorder',
        'Get-GoogleRecording',
        'Get-GoogleRecordingTranscript',
        'Save-GoogleRecordingAudio'
    )
    FunctionsToExport      = @()
    AliasesToExport        = @()
    VariablesToExport      = @()
    PrivateData            = @{
        PSData = @{
            Tags       = @('GoogleRecorder', 'Pixel', 'Transcript', 'Multiplex')
            ProjectUri = 'https://github.com/IntelliTect-dev/Multiplex/tree/main/services/GoogleRecorder'
        }
    }
}
