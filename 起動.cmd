@echo off
rem Oracle AI Database 26ai 学習シミュレーターを起動する(dist が無ければビルドしてから起動)
cd /d "%~dp0"
if not exist "dist\OracleSim.App.exe" (
  echo 初回のためビルドしています...
  dotnet publish src\OracleSim.App -c Release -o dist -nologo -v q
)
start "" "dist\OracleSim.App.exe"
