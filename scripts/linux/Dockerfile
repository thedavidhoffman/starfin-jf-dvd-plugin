FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:bef136a371963aaa46ec97882845ef6f54dec15728bb4b128b1c2a400ffbc9b4
RUN apt-get update && apt-get install -y --no-install-recommends build-essential meson ninja-build pkg-config python3 patchelf zip libx11-6 libx11-xcb1 dvdauthor genisoimage libshaderc1 libvulkan1 mesa-vulkan-drivers && rm -rf /var/lib/apt/lists/*
WORKDIR /work
