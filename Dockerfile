# Linux image with the ASP.NET Core app (Kestrel or hyper) and the pure-Rust hyper baseline.
#
#   podman build -t localhost/hyper-dotnet:latest .
#   podman run --rm -p 7878:7878 localhost/hyper-dotnet:latest                      # hyper
#   podman run --rm -p 7878:7878 localhost/hyper-dotnet:latest --server=kestrel     # Kestrel
#   podman run --rm -p 7878:7878 --entrypoint /usr/local/bin/hyper-serve localhost/hyper-dotnet:latest 0.0.0.0:7878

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

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=app /app ./
COPY --from=native /src/target/release/examples/serve /usr/local/bin/hyper-serve

EXPOSE 7878
ENTRYPOINT ["dotnet", "HelloHyper.dll", "--urls=http://0.0.0.0:7878", "--Logging:LogLevel:Default=Warning"]
