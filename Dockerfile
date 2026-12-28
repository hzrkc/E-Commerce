FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY . .
ARG PROJECT
RUN dotnet publish "src/$PROJECT" -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
ARG PROJECT
ENV ENTRY_DLL="$PROJECT.dll"
CMD ["sh", "-c", "exec dotnet \"$ENTRY_DLL\""]
