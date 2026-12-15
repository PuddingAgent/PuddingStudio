FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-noble@sha256:db6fcdd710c211641d62440426fc18c60a374901a3d50a9861efb033d09dfd5c
WORKDIR /opt/puddingstudio/current
COPY release/ ./
COPY --chmod=0755 healthcheck.sh /usr/local/bin/pudding-health
USER 995:995
ENTRYPOINT ["/bin/sh", "-c", "umask 077; exec dotnet PuddingAgent.dll --data-root /var/lib/puddingstudio/data"]
