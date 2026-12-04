# noren (.NET のアプリ、src/Noren) のイメージ。
#
#   docker build -t noren .
#
# 環境変数・ポート・ボリュームの場所は、前の SvelteKit のアプリのイメージと同じ。DB とファイルをそのまま引き継げる。

# QR の読み取りに使う zxing-wasm の JS と wasm だけを npm から取る (外の CDN に頼らず自分で配る)
FROM oven/bun:1.4.5-slim AS js
WORKDIR /src
COPY package.json bun.lock ./
RUN bun i --frozen-lockfile --ignore-scripts
RUN mkdir -p /out/zxing/iife/reader /out/zxing/reader \
  && cp node_modules/zxing-wasm/dist/iife/reader/index.js /out/zxing/iife/reader/ \
  && cp node_modules/zxing-wasm/dist/reader/zxing_reader.wasm /out/zxing/reader/

FROM mcr.microsoft.com/dotnet/sdk:11.0.100-resolute AS build
WORKDIR /src
COPY global.json Directory.Build.props Noren.slnx ./
COPY src/Noren/Noren.csproj src/Noren/
RUN dotnet restore src/Noren/Noren.csproj
COPY src/Noren/ src/Noren/
RUN dotnet publish src/Noren/Noren.csproj -c Release --no-restore -o /out/app
# 配信用のイメージにはシェルが無いので、DB とファイルの置き場もここで作っておく
RUN mkdir -p /out/data /out/files

# 配信用はシェルもパッケージマネージャも無い chiseled の ASP.NET Core。uid 1000:1000 で動かす
# (前の SvelteKit のアプリのイメージと同じ。ボリュームの DB とファイルは 1000 のもの)
FROM mcr.microsoft.com/dotnet/aspnet:11.0.0-resolute-chiseled
WORKDIR /usr/src/app
EXPOSE 3000
ENV PORT=3000
ENV DB_PATH=/usr/src/app/data/noren.db
ENV PRODUCTS_DIR=/usr/src/app/files
ENV ZXING_DIR=/usr/src/app/zxing
COPY --from=build --chown=1000:1000 /out/data ./data
COPY --from=build --chown=1000:1000 /out/files ./files
COPY --from=js /out/zxing ./zxing
# アプリは WORKDIR に直に置く (wwwroot と静的ファイルの目録を、起動したところから読む)
COPY --from=build /out/app ./
USER 1000:1000
VOLUME ["/usr/src/app/data", "/usr/src/app/files"]
ENTRYPOINT ["dotnet", "Noren.dll"]
