@echo off
cd /d "%~dp0"
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe /codepage:65001 /out:AutoEnter.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll /lib:C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF /r:UIAutomationClient.dll /r:UIAutomationTypes.dll /r:WindowsBase.dll AutoEnter.cs
