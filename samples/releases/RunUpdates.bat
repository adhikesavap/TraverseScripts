@echo off
rem Sample runner in the shape TraverseScripts understands (see README, "The runner").
set FILENAME=%DBNAME%_*
:check_version
sqlcmd -E -S %SERVERNAME% -Q ":EXIT(SELECT max([PatchNumber]) FROM [%DBNAME%].[%SCHEMANAME%].[SchemaChangeLog])"
if %ERRORLEVEL%==0 goto install_v01000001
if %ERRORLEVEL%==1 goto install_v01000002
if %ERRORLEVEL%==2 goto install_v01000002
if %ERRORLEVEL%==3 goto install_v01000003
if %ERRORLEVEL%==4 goto install_v01000004
goto exit

:install_v01000000
echo installing v01.00.0000
cd .\v01.00.0000
for /f %%F in ('dir %FILENAME%.sql /b /o:-n') do (
    echo %%F
    if     "%tdbName%"=="NotApplicable" sqlcmd -E -S %SERVERNAME% -i%%F -b
    if not "%tdbName%"=="NotApplicable" sqlcmd -E -S %SERVERNAME% -i%%F -b  -v tdbName =%tdbName%
)
cd ..
goto install_v01000001

:install_v01000001
echo installing v01.00.0001
cd .\v01.00.0001
for /f %%F in ('dir %FILENAME%.sql /b /o:-n') do (
    echo %%F
    if     "%tdbName%"=="NotApplicable" sqlcmd -E -S %SERVERNAME% -i%%F -b
    if not "%tdbName%"=="NotApplicable" sqlcmd -E -S %SERVERNAME% -i%%F -b  -v tdbName =%tdbName%
)
cd ..
goto install_v01000002

:install_v01000002
echo installing v01.00.0002
cd .\v01.00.0002
for /f %%F in ('dir %FILENAME%.sql /b /o:-n') do (
    echo %%F
    if     "%tdbName%"=="NotApplicable" sqlcmd -E -S %SERVERNAME% -i%%F -b
    if not "%tdbName%"=="NotApplicable" sqlcmd -E -S %SERVERNAME% -i%%F -b  -v tdbName =%tdbName%
)
cd ..
goto install_v01000003

:install_v01000003
echo installing v01.00.0003
cd .\v01.00.0003
for /f %%F in ('dir %FILENAME%.sql /b /o:-n') do (
    echo %%F
    if     "%tdbName%"=="NotApplicable" sqlcmd -E -S %SERVERNAME% -i%%F -b
    if not "%tdbName%"=="NotApplicable" sqlcmd -E -S %SERVERNAME% -i%%F -b  -v tdbName =%tdbName%
)
cd ..
goto install_v01000004

:install_v01000004
echo Version 4 is not yet ready
goto end

:exit
echo == An error occurred, exiting.
:end
