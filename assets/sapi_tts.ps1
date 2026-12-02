param(
    [Parameter(Mandatory = $true)][string]$InFile,
    [Parameter(Mandatory = $true)][string]$OutFile,
    [string]$Voice = ""
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Speech

$text = [System.IO.File]::ReadAllText($InFile, [System.Text.Encoding]::UTF8)
$synth = New-Object System.Speech.Synthesis.SpeechSynthesizer
try {
    if ($Voice) {
        $synth.SelectVoice($Voice)
    }
    else {
        $ko = $synth.GetInstalledVoices() | Where-Object { $_.Enabled -and $_.VoiceInfo.Culture.Name -eq 'ko-KR' } | Select-Object -First 1
        if ($ko) { $synth.SelectVoice($ko.VoiceInfo.Name) }
    }
    $synth.SetOutputToWaveFile($OutFile)
    $synth.Speak($text)
}
finally {
    $synth.Dispose()
}
