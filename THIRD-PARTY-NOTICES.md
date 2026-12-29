# Third-party notices

This repository's own files (build scripts, `CachesteadService`, `CachesteadManager`, documentation) are under the [Apache License 2.0](LICENSE). They started as a fork of [redis-windows](https://github.com/redis-windows/redis-windows), which is under the same license; see [NOTICE](NOTICE).

**The Apache License does not cover the third-party programs and libraries in the release zips.** Those keep their own licenses, listed here. The zips carry the license texts in the `licenses` folder, copied at build time from the exact versions that were built (`scripts/collect-licenses.sh`). `licenses/SOURCES.txt` lists those versions and where their source code is.

| Component | Files in the zip | License | Texts in the zip |
|-----------|------------------|---------|------------------|
| [Redis](https://github.com/redis/redis) | `redis-*.exe`, `redis.conf`, `sentinel.conf` | RSALv2, SSPLv1 or AGPLv3, at your choice; code from Redis 7.2 and earlier is BSD 3-Clause | `licenses/redis/LICENSE.txt`, `REDISCONTRIBUTIONS.txt` |
| Libraries inside Redis: hiredis, linenoise, Lua and its extensions, HdrHistogram, fpconv, xxHash, TRE, CRoaring, LZF and others | inside `redis-*.exe` | BSD, MIT, Boost, CC0, Apache-2.0 and similar permissive licenses | `licenses/redis/deps/`, `licenses/redis/source-notices.txt` |
| [MSYS2 runtime](https://github.com/msys2/msys2-runtime), based on [Cygwin](https://cygwin.com) and newlib | `msys-2.0.dll` | LGPL 3.0 or later with Cygwin's linking exception; newlib parts under BSD-style licenses | `licenses/msys2-runtime/` |
| [OpenSSL](https://openssl-library.org) | `msys-crypto-*.dll`, `msys-ssl-*.dll` | Apache License 2.0 | `licenses/openssl/` |
| [GCC](https://gcc.gnu.org) runtime libraries | `msys-gcc_s-seh-1.dll`, `msys-stdc++-6.dll` | GPL 3.0 or later with the GCC Runtime Library Exception 3.1 | `licenses/gcc/` |
| [.NET](https://github.com/dotnet/dotnet) runtime and Microsoft.Extensions libraries | inside `CachesteadService.exe` | MIT, plus the notices of its own third-party code | `licenses/dotnet/` (only in the `with-Service` zip) |

`CachesteadManager.exe` contains only this project's code; it uses the .NET Framework that is part of Windows.

## Redis: license and changes

Redis 8 is offered by Redis Ltd under a choice of three licenses. This project redistributes the Redis programs under the **GNU Affero General Public License v3** (AGPLv3). `licenses/redis/LICENSE.txt` has all three texts; the choice between them is also yours.

**The Redis programs here are modified versions, not the ones Redis Ltd publishes** (changed since December 2026). `scripts/build-msys2.sh` makes every change and is the complete list:

- the startup banner names this project;
- `src/server.c`: `INFO server` has one more line, `source_code`, with a link to the source of the build (see below);
- `src/aof.c`: `preload-file` compares files instead of the text of their paths, so it can't delete the server's own append-only files;
- the Windows version details, the application manifest and the icon are added to the programs;
- the Makefile leaves out the module tests, and the Redis 8 modules (JSON, search, time series, probabilistic types) are not built;
- `redis.conf` and `sentinel.conf` set `maxclients 2000`, and `redis.conf` uses a relative `pidfile` and loads no modules.

No other Redis source code is changed. **Source code:** the exact Redis commit is in `toolchain/source.lock`, `licenses/SOURCES.txt` and the version details of each program, from <https://github.com/redis/redis>. The scripts that change and build it are in <https://github.com/pveiga2/cachestead-msys2>, at the tag of the release.

**Source code for people who use a server over a network** (section 13 of the AGPLv3): a running server gives the link to its own source in the `source_code` line of `INFO server` (`redis-cli INFO server`), from the first release after 8.12.2-r2. The link names the exact commit of this repository. If you change the programs yourself and let others use them over a network, that section asks you to offer them your version's source: put your own link there (`project_url` in `scripts/build-msys2.sh`).

## MSYS2, GCC and OpenSSL DLLs

These DLLs are the unmodified files from the MSYS2 packages pinned in `toolchain/toolchain.lock`. `licenses/SOURCES.txt` links the source package of each. You can replace them with your own build of the same library: the programs load them from their own folder.

## Configuration guide

The option descriptions and configuration excerpts in `docs/config` are quoted from Redis's `redis.conf`. They are Copyright (c) Redis Ltd. and contributors and stay under Redis's licenses (above); `docs/config/REDIS-LICENSE.txt` and `docs/config/REDISCONTRIBUTIONS.txt` have the texts.

## Trademarks

Redis is a registered trademark of Redis Ltd. Any rights therein are reserved to Redis Ltd. Following Redis Ltd's [trademark policy](https://redis.io/legal/trademark-policy/), this project has a name of its own, Cachestead, and uses the name Redis only to say what these programs are derived from: portions of Cachestead are derived from Redis® Open Source version 8.12.2. This project is not affiliated with, endorsed by, or sponsored by Redis Ltd, and does not use the Redis logo. Windows is a trademark of Microsoft. Other names belong to their owners.

## No warranty

Everything is provided "AS IS", without warranties or conditions of any kind; see the disclaimers in each license and the [Disclaimer](README.md#disclaimer) in the README.
