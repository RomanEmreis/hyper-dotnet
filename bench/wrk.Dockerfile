# Load generators: wrk (HTTP/1.1, closed loop), wrk2 (HTTP/1.1, constant rate with
# coordinated-omission-corrected latency), h2load and nghttp (HTTP/2, nghttp2).
FROM docker.io/library/alpine:3.22 AS wrk2
RUN apk add --no-cache build-base openssl-dev zlib-dev git luajit-dev luajit
# wrk2's bundled LuaJIT 2.0 panics on musl ("unprotected error in call to Lua API"): use Alpine's LuaJIT 2.1.
RUN git clone --depth 1 https://github.com/giltene/wrk2.git /src && cd /src \
    && sed -i -e 's#^LIBS    := -lluajit $(LIBS)#LIBS    := -lluajit-5.1 $(LIBS)#' \
              -e 's#^CFLAGS  += -I$(LDIR)#CFLAGS  += -I/usr/include/luajit-2.1#' \
              -e 's#cd $(LDIR) \&\& ./luajit -b#luajit -b#' \
              -e 's#^$(OBJ): config.h Makefile $(LDIR)/libluajit.a#$(OBJ): config.h Makefile#' Makefile \
    && sed -i 's/struct luaL_reg/struct luaL_Reg/g' src/script.c \
    && make -j"$(nproc)" >/tmp/make.log 2>&1 || (tail -30 /tmp/make.log; exit 1)

FROM docker.io/library/alpine:3.22

RUN apk add --no-cache lscpu wrk nghttp2 luajit libgcc
COPY --from=wrk2 /src/wrk /usr/local/bin/wrk2

COPY scripts/ /scripts/
RUN chmod +x /scripts/*.sh

ENTRYPOINT ["wrk"]
