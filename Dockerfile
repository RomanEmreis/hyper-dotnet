# Linux image with the ASP.NET Core app (Kestrel or hyper) and the pure-Rust hyper baseline.
#
#   podman build -t localhost/hyper-dotnet:latest .
#   podman run --rm -p 7878:7878 localhost/hyper-dotnet:latest                      # hyper, JIT
#   podman run --rm -p 7878:7878 localhost/hyper-dotnet:latest --server=kestrel     # Kestrel, JIT
#   podman run --rm -p 7878:7878 --entrypoint /usr/local/bin/hyper-serve localhost/hyper-dotnet:latest 0.0.0.0:7878
#
# Native AOT builds (pass --urls etc. yourself when overriding the entrypoint):
#   /app-aot/HelloHyper       Rust library statically linked into the executable (DirectPInvoke)
#   /app-aot-dyn/HelloHyper   Rust library loaded from libhyper_server.so at runtime

FROM docker.io/library/rust:1-bookworm AS native
WORKDIR /src
COPY hyper-server/Cargo.toml hyper-server/Cargo.lock ./
COPY hyper-server/src ./src
COPY hyper-server/examples ./examples
RUN cargo build --locked --release --lib --example serve

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS app
WORKDIR /src
COPY src/HelloHyper/ ./HelloHyper/
COPY --from=native /src/target/release/libhyper_server.so /native/
RUN dotnet publish HelloHyper/HelloHyper.csproj -c Release -o /app \
    -p:SkipCargoBuild=true -p:RustTargetDir=/native

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS aot
RUN apt-get update \
    && apt-get install -y --no-install-recommends clang zlib1g-dev \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /src
COPY src/HelloHyper/ ./HelloHyper/
COPY --from=native /src/target/release/libhyper_server.so /src/target/release/libhyper_server.a /native/
RUN dotnet publish HelloHyper/HelloHyper.csproj -c Release -r linux-x64 -o /app-aot \
    -p:PublishAot=true -p:HyperStaticLink=true -p:SkipCargoBuild=true -p:RustTargetDir=/native
RUN dotnet publish HelloHyper/HelloHyper.csproj -c Release -r linux-x64 -o /app-aot-dyn \
    -p:PublishAot=true -p:SkipCargoBuild=true -p:RustTargetDir=/native

# Self-signed benchmark certificate (ECDSA P-256) shared by all servers: /certs/cert.pem, /certs/key.pem.
FROM docker.io/library/alpine:3.22 AS certs
RUN apk add --no-cache openssl && mkdir /certs     && openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -days 3650        -keyout /certs/key.pem -out /certs/cert.pem -subj "/CN=server"        -addext "subjectAltName=DNS:server,DNS:localhost,IP:127.0.0.1"     && chmod 644 /certs/*.pem

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=app /app ./
COPY --from=aot /app-aot /app-aot
COPY --from=aot /app-aot-dyn /app-aot-dyn
COPY --from=native /src/target/release/examples/serve /usr/local/bin/hyper-serve
COPY --from=certs /certs /certs

EXPOSE 7878
ENTRYPOINT ["dotnet", "HelloHyper.dll", "--urls=http://0.0.0.0:7878", "--Logging:LogLevel:Default=Warning"]
