Option Explicit

Dim defender, status, found, shell, localSetting, policySetting
Set defender = GetObject("winmgmts:\\.\root\Microsoft\Windows\Defender")
found = False
For Each status In defender.ExecQuery("SELECT * FROM MSFT_MpComputerStatus")
    If status.AntivirusEnabled And status.RealTimeProtectionEnabled Then
        found = True
        WScript.Echo "Defender Antivirus and real-time protection are enabled. Signatures " & status.AntivirusSignatureVersion
    End If
Next
If Not found Then WScript.Quit 1

Set shell = CreateObject("WScript.Shell")
On Error Resume Next
localSetting = shell.RegRead("HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\SmartScreenEnabled")
policySetting = shell.RegRead("HKLM\SOFTWARE\Policies\Microsoft\Windows\System\EnableSmartScreen")
On Error GoTo 0
If LCase(CStr(localSetting)) = "off" Or CStr(policySetting) = "0" Then
    WScript.Echo "SmartScreen is disabled."
    WScript.Quit 1
End If
WScript.Echo "SmartScreen configuration is enabled or uses Windows defaults."
