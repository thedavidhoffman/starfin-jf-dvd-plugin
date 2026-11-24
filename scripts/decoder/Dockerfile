FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:bef136a371963aaa46ec97882845ef6f54dec15728bb4b128b1c2a400ffbc9b4
RUN apt-get update && apt-get install -y --no-install-recommends build-essential gcc-mingw-w64-x86-64 python3 && rm -rf /var/lib/apt/lists/*
WORKDIR /work
