@echo off
powershell -NoProfile -Command "Start-Process -FilePath '%~dp0skydive.cmd' -Verb RunAs"
