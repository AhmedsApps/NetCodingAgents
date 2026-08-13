@echo off
echo Killing CodingAgents Server, Worker, and Web Client...

taskkill /IM CodingAgents.Server.exe /F
taskkill /IM CodingAgents.Worker.exe /F
taskkill /IM CodingAgents.WebClient.exe /F

echo Done!
pause
