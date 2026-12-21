# ---------------------------------------------------------------------------
# denpa-hub。Native AOT で実行ファイル 1 個にし、chiseled に置く。
#
# **arch ごとに、その arch のランナーで組む** (AOT のクロスはリンカの揃え直しが要るので、
# 組む段を `--platform=$BUILDPLATFORM` にはしない)。土台は digest で留める。
# 組む段 (-aot) と実行の段は同じ Ubuntu なので、実行ファイルが求める glibc が実行の段にある。
# ---------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/sdk:11.0-resolute-aot@sha256:547160aa4fcc8db1102b1e06d5765411a8b17ebc889db25da513428ad74b3bb7 AS build
ARG TARGETARCH
# 上流へ送る User-Agent に載せるバージョン (CI がタグの名前を渡す)
ARG VERSION=0.0.0
WORKDIR /build
COPY global.json ./
COPY src/DenpaHub/ src/DenpaHub/
RUN case "${TARGETARCH:-amd64}" in \
      amd64) rid=linux-x64 ;; \
      arm64) rid=linux-arm64 ;; \
      *) echo "対応していない arch: ${TARGETARCH}" >&2; exit 1 ;; \
    esac && \
    dotnet publish src/DenpaHub/DenpaHub.csproj -c Release -r "${rid}" -p:Version="${VERSION#v}" -o /out && \
    rm -f /out/*.dbg

# ---------------------------------------------------------------------------
# 実行。chiseled の runtime-deps (glibc・libssl・CA 証明書・libstdc++ を含む。ECDH と AES-GCM は OpenSSL を使う)。
# シェルも apt も無い。root では動かさない (Deployment の runAsUser と同じ 65532)
# ---------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/runtime-deps:11.0.1-resolute-chiseled@sha256:35afbb04b2c3bef1648e794eec329de7124c1bc492fcfd3e600dbd704e5e8f90
COPY --from=build /out/denpa-hub /app/denpa-hub
# ランキングと実況の SQLite (Microsoft.Data.Sqlite が組み込みで持つもの)。実行ファイルの隣から読む
COPY --from=build /out/libe_sqlite3.so /app/libe_sqlite3.so
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER 65532:65532
ENTRYPOINT ["/app/denpa-hub"]
