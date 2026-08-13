@echo off
echo Starting CodingAgents Server...
start "CodingAgents Server" cmd /k "cd src\CodingAgents.Server && dotnet run"

echo Starting CodingAgents Worker...
start "CodingAgents Worker" cmd /k "cd src\CodingAgents.Worker && dotnet run"

echo Starting CodingAgents Web Client...
start "CodingAgents WebClient" cmd /k "cd src\CodingAgents.WebClient && dotnet run"

echo All three projects (Server, Worker, WebClient) have been started in separate windows!
pause
