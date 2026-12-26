# Consultez https://aka.ms/customizecontainer pour savoir comment personnaliser votre conteneur de débogage et comment Visual Studio utilise ce Dockerfile pour générer vos images afin d’accélérer le débogage.

# Cet index est utilisé lors de l’exécution à partir de VS en mode rapide (par défaut pour la configuration de débogage)
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
USER $APP_UID
WORKDIR /app
EXPOSE 8080
EXPOSE 8081


# Cette phase est utilisée pour générer le projet de service
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY ["StlExplorerServer/StlExplorerServer.csproj", "StlExplorerServer/"]
COPY ["ClassLibStlExploServ/ClassLibStlExploServ.csproj", "ClassLibStlExploServ/"]
RUN dotnet restore "./StlExplorerServer/StlExplorerServer.csproj" -p:ServerOnly=true
COPY . .
WORKDIR "/src/StlExplorerServer"
RUN dotnet build "./StlExplorerServer.csproj" -c $BUILD_CONFIGURATION -o /app/build -p:ServerOnly=true

# Cette étape permet de publier le projet de service à copier dans la phase finale
FROM build AS publish
ARG BUILD_CONFIGURATION=Release
RUN dotnet publish "./StlExplorerServer.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false -p:ServerOnly=true

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS meshopt
RUN apt-get update && apt-get install -y --no-install-recommends g++ && rm -rf /var/lib/apt/lists/*
ADD --checksum=sha256:ca4f47d451201593904b9e3067fa54b65db94bc34ab5173864950862b748a145 https://github.com/zeux/meshoptimizer/archive/refs/tags/v1.3.tar.gz /tmp/meshopt.tar.gz
RUN mkdir /tmp/meshopt && tar -xzf /tmp/meshopt.tar.gz -C /tmp/meshopt --strip-components=1 && g++ -O3 -DNDEBUG -fPIC -shared /tmp/meshopt/src/*.cpp -o /libmeshoptimizer.so

# Cette phase est utilisée en production ou lors de l’exécution à partir de VS en mode normal (par défaut quand la configuration de débogage n’est pas utilisée)
FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
COPY --from=meshopt /libmeshoptimizer.so .
COPY --from=meshopt /tmp/meshopt/LICENSE.md ./meshoptimizer-LICENSE.md
# Créer le répertoire de configuration modifiable (volume Docker)
# avec les permissions de l'utilisateur non-root de l'application
USER root
RUN mkdir -p /app/config /app/cache && chown $APP_UID:0 /app/config /app/cache
USER $APP_UID
ENTRYPOINT ["dotnet", "StlExplorerServer.dll"]