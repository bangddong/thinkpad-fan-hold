# Third-party components / 제3자 구성요소

## LpcACPIEC.bin (PawnIO module)
- Copyright (C) 2023 namazso <admin@namazso.eu>
- License: **GNU LGPL 2.1 or later** (`SPDX-License-Identifier: LGPL-2.1-or-later`) — full text: `third_party/PawnIO.Modules/COPYING`
- Version: **PawnIO.Modules release 0.2.11**, official signed build, **unmodified**
  - SHA-256 `C38FD116E7AFF4D1FDB0A494E296BE0A6708E5A22FC72F14587442FB7F8F7906`
  - Identical to `LpcACPIEC.bin` in https://github.com/namazso/PawnIO.Modules/releases/download/0.2.11/release_0_2_11.zip
- Source: https://github.com/namazso/PawnIO.Modules/tree/0.2.11
  - A copy of `LpcACPIEC.p` is included in `third_party/PawnIO.Modules/`.
  - It needs `pawnio.inc` from the PawnIO repository (https://github.com/namazso/PawnIO) to compile.
- The service loads the module from a separate file at run time.
  - It can be replaced with another official signed build of the same module.
  - PawnIO loads only signed modules.
- The module comes with no warranty (LGPL 2.1 §15–16).

한국어 요약: 이 모듈은 namazso의 PawnIO.Modules 0.2.11 공식 서명 빌드를 수정 없이 그대로 쓴 것입니다(LGPL 2.1 이상). 라이선스 전문과 소스 사본을 `third_party/PawnIO.Modules/`에 함께 넣었습니다.

## PawnIO driver
- https://pawnio.eu — not included. Users install it themselves.
