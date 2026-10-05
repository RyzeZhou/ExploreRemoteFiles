# erf-agent — ERF WSL 常驻元数据 agent
# 开发迭代直接在发行版内 make（见 README「构建」）。
# musl 静态分发形态放 C2c（musl-gcc 就绪后启用 static 目标）。

CC      ?= cc
CFLAGS  ?= -O2 -Wall -Wextra -std=c11 -D_GNU_SOURCE -D_FILE_OFFSET_BITS=64

all: erf-agent

erf-agent: erf-agent.c
	$(CC) $(CFLAGS) -o $@ $<

# C2c：musl 静态链接（产物 100-300KB，零 libc 依赖）
static:
	@command -v musl-gcc >/dev/null 2>&1 || { echo "musl-gcc 未安装（C2c 项）"; exit 1; }
	musl-gcc -O2 -Wall -Wextra -std=c11 -D_GNU_SOURCE -D_FILE_OFFSET_BITS=64 \
		-static -o erf-agent-static erf-agent.c

clean:
	rm -f erf-agent erf-agent-static

.PHONY: all static clean
