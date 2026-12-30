FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/MailReminder.Worker -c Release -o /out/worker \
 && dotnet publish src/MailReminder.Cli -c Release -o /out/cli

FROM mcr.microsoft.com/dotnet/runtime:10.0
# tesseract is added in phase 7
RUN groupadd -g 568 apps && useradd -u 568 -g 568 -M -s /usr/sbin/nologin apps
COPY --from=build /out /app
USER 568:568
WORKDIR /app/worker
ENTRYPOINT ["dotnet", "MailReminder.Worker.dll"]
