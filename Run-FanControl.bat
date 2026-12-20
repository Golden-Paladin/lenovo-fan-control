@echo off
rem Launches Legion Fan Control as Administrator (needed for Lenovo WMI access)
powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process powershell -Verb RunAs -ArgumentList '-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"%~dp0FanControl.ps1\"'"
