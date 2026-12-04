# Reaper dead-code analysis

- Model: `google/gemma-4-e4b`
- Candidates reviewed: 20
- Likely dead: 12
- Needs review: 0
- Likely used: 8

> Model verdicts are review evidence, not proof that code is removable.

## Likely dead

### `QQOpCode`

- Node: `src_opendeepwiki_chat_providers_qq_qqmodels_opendeepwiki_chat_providers_qq_qqopcode`
- Source: `src/OpenDeepWiki/Chat/Providers/QQ/QQModels.cs:L839`
- Confidence: 1%
- Removal risk: low
- Connections: 0
- Reason: No connections found (incoming or outgoing), suggesting this class is unused in the current context.
- Evidence:
  - incoming_connections: 0
  - outgoing_connections: 0
  - total_connections: 0

### `QQEventType`

- Node: `src_opendeepwiki_chat_providers_qq_qqmodels_opendeepwiki_chat_providers_qq_qqeventtype`
- Source: `src/OpenDeepWiki/Chat/Providers/QQ/QQModels.cs:L890`
- Confidence: 1%
- Removal risk: low
- Connections: 0
- Reason: No connections found (incoming or outgoing), suggesting this class is unused in the current context.
- Evidence:
  - incoming_connections: 0
  - outgoing_connections: 0
  - total_connections: 0

### `QQMsgType`

- Node: `src_opendeepwiki_chat_providers_qq_qqmodels_opendeepwiki_chat_providers_qq_qqmsgtype`
- Source: `src/OpenDeepWiki/Chat/Providers/QQ/QQModels.cs:L931`
- Confidence: 1%
- Removal risk: low
- Connections: 0
- Reason: No connections found (incoming or outgoing), suggesting this class is unused in the current context.
- Evidence:
  - incoming_connections: 0
  - outgoing_connections: 0
  - total_connections: 0

### `WeChatMsgType`

- Node: `src_opendeepwiki_chat_providers_wechat_wechatmodels_opendeepwiki_chat_providers_wechat_wechatmsgtype`
- Source: `src/OpenDeepWiki/Chat/Providers/WeChat/WeChatModels.cs:L428`
- Confidence: 1%
- Removal risk: low
- Connections: 0
- Reason: No connections found (incoming or outgoing), suggesting this class is unused in the current context.
- Evidence:
  - incoming_connections: 0
  - outgoing_connections: 0
  - total_connections: 0

### `createScriptURL()`

- Node: `src_opendeepwiki_exportassets_mermaid_min_createscripturl`
- Source: `src/OpenDeepWiki/ExportAssets/mermaid.min.js:L2`
- Confidence: 1%
- Removal risk: low
- Connections: 0
- Reason: The provided source excerpt shows no evidence of this function being called or used within the context of the file, suggesting it is unused code.
- Evidence:
  - incoming_connections: 0
  - outgoing_connections: 0
  - total_connections: 0

### `fracDen()`

- Node: `src_opendeepwiki_exportassets_mermaid_min_fracden`
- Source: `src/OpenDeepWiki/ExportAssets/mermaid.min.js:L2`
- Confidence: 1%
- Removal risk: low
- Connections: 0
- Reason: The provided source excerpt shows no evidence of this function being called or used within the context of the file, suggesting it is unused code.
- Evidence:
  - incoming_connections: 0
  - outgoing_connections: 0
  - total_connections: 0

### `fracNum()`

- Node: `src_opendeepwiki_exportassets_mermaid_min_fracnum`
- Source: `src/OpenDeepWiki/ExportAssets/mermaid.min.js:L2`
- Confidence: 1%
- Removal risk: low
- Connections: 0
- Reason: The provided source excerpt shows no evidence of this function being called or used within the context of the file, suggesting it is unused code.
- Evidence:
  - incoming_connections: 0
  - outgoing_connections: 0
  - total_connections: 0

### `hY()`

- Node: `src_opendeepwiki_exportassets_mermaid_min_hy`
- Source: `src/OpenDeepWiki/ExportAssets/mermaid.min.js:L2`
- Confidence: 1%
- Removal risk: low
- Connections: 0
- Reason: The provided source excerpt shows no evidence of this function being called or used within the context of the file, suggesting it is unused code.
- Evidence:
  - incoming_connections: 0
  - outgoing_connections: 0
  - total_connections: 0

### `isTight()`

- Node: `src_opendeepwiki_exportassets_mermaid_min_istight`
- Source: `src/OpenDeepWiki/ExportAssets/mermaid.min.js:L2`
- Confidence: 1%
- Removal risk: low
- Connections: 0
- Reason: The provided source excerpt shows no evidence of this function being called or used within the current context. It appears to be an internal utility function related to icon/SVG processing, but without usage evidence, it is a candidate for@
- Evidence:
  - incoming_connections: 0
  - outgoing_connections: 0
  - total_connections: 0

### `isTrusted()`

- Node: `src_opendeepwiki_exportassets_mermaid_min_istrusted`
- Source: `src/OpenDeepWiki/ExportAssets/mermaid.min.js:L2`
- Confidence: 1%
- Removal risk: low
- Connections: 0
- Reason: The provided source excerpt shows no evidence of this function being called or used within the current context. It appears to be an internal utility function related to icon/SVG processing, but without usage evidence, it is a candidate for@
- Evidence:
  - incoming_connections: 0
  - outgoing_connections: 0
  - total_connections: 0

### `mY()`

- Node: `src_opendeepwiki_exportassets_mermaid_min_my`
- Source: `src/OpenDeepWiki/ExportAssets/mermaid.min.js:L2`
- Confidence: 1%
- Removal risk: low
- Connections: 0
- Reason: The provided source excerpt shows no evidence of this function being called or used within the current context. It appears to be an internal utility function related to icon/SVG processing, but without usage evidence, it is a candidate for@
- Evidence:
  - incoming_connections: 0
  - outgoing_connections: 0
  - total_connections: 0

### `oAe()`

- Node: `src_opendeepwiki_exportassets_mermaid_min_oae`
- Source: `src/OpenDeepWiki/ExportAssets/mermaid.min.js:L2`
- Confidence: 1%
- Removal risk: low
- Connections: 0
- Reason: The provided source excerpt shows no evidence of this function being called or used within the current context. It appears to be an internal utility function related to icon/SVG processing, but without usage evidence, it is a candidate for@
- Evidence:
  - incoming_connections: 0
  - outgoing_connections: 0
  - total_connections: 0


## Needs review

None.

## Likely used

### `WeChatEventType`

- Node: `src_opendeepwiki_chat_providers_wechat_wechatmodels_opendeepwiki_chat_providers_wechat_wechateventtype`
- Source: `src/OpenDeepWiki/Chat/Providers/WeChat/WeChatModels.cs:L484`
- Confidence: 1%
- Removal risk: low
- Connections: 0
- Reason: This class contains constants (Subscribe, Unsubscribe, Scan) that define specific WeChat event types. Given the context of a chat provider integration, these constants are likely used to handle incoming or outgoing WeChat events and thus it
- Evidence:
  - L489: public const string Subscribe = "subscribe";
  - L494: public const string Unsubscribe = "unsubscribe";
  - L499: public const string Scan = "SCAN";

### `c()`

- Node: `src_opendeepwiki_exportassets_highlight_min_c`
- Source: `src/OpenDeepWiki/ExportAssets/highlight.min.js:L43`
- Confidence: 1%
- Removal risk: low
- Connections: 0
- Reason: This function `c(e)` is used to convert various inputs into a string representation, likely for regex or parsing operations within the highlighting library. It is part of the core logic of `highlight.min.js` and appears to be actively used.
- Evidence:
  - L44: function c(e){return e?"string"==typeof e?e:e.source:null}

### `k()`

- Node: `src_opendeepwiki_exportassets_highlight_min_k`
- Source: `src/OpenDeepWiki/ExportAssets/highlight.min.js:L280`
- Confidence: 1%
- Removal risk: low
- Connections: 0
- Reason: This function `k(e)` is used to map input strings (like language names) to internal identifiers (`i`) within the highlighting library. It is part of the core initialization and configuration logic.
- Evidence:
  - L280: function k(e,{languageName:n}){"string"==typeof e&&(e=[e]),e.forEach((e=>{    281 \| i[e.toLowerCase()]=n}))}

### `G6e()`

- Node: `src_opendeepwiki_exportassets_mermaid_min_g6e`
- Source: `src/OpenDeepWiki/ExportAssets/mermaid.min.js:L1`
- Confidence: 1%
- Removal risk: low
- Connections: 0
- Reason: This file contains the complete implementation of a Mermaid diagram renderer. It is essential for rendering diagrams and must be considered actively used if the feature is enabled.
- Evidence:
  - L1: "use strict";var __esbuild_esm_mermaid_nm;(__esbuild_esm_mermaid_nm\|\|={}).mermaid=(()=>{... // large body of code for Mermaid rendering operations ... })

### `r()`

- Node: `src_opendeepwiki_exportassets_mermaid_min_h2_r`
- Source: `src/OpenDeepWiki/ExportAssets/mermaid.min.js:L1`
- Confidence: 1%
- Removal risk: low
- Connections: 0
- Reason: This node appears to be part of the main library initialization and contains core functions for handling Mermaid diagram generation, including SVG conversion (`iconToSVG`) and HTML creation (`iconToHTML`). It is a foundational part of the `
- Evidence:
  - The code contains initialization logic (`R3`, `zW`) and core functions like `iconToSVG` (via `O8`, `P8`), which are essential for the library's functionality. The presence of these functions indicates active use in the application context.

### `T()`

- Node: `src_opendeepwiki_exportassets_mermaid_min_yf_t`
- Source: `src/OpenDeepWiki/ExportAssets/mermaid.min.js:L2`
- Confidence: 1%
- Removal risk: low
- Connections: 0
- Reason: This node contains the same core library initialization and functions as `src_opendeepwiki_exportassets_mermaid_min_h2_r`, including SVG conversion and HTML creation. It is functionally coupled with the main library entry point.
- Evidence:
  - The code contains initialization logic (`R3`, `zW`) and core functions for handling Mermaid diagram generation, including SVG conversion (`iconToSVG`) and HTML creation (`iconToHTML`). The presence of these functions indicates active use in

### `cramp()`

- Node: `src_opendeepwiki_exportassets_mermaid_min_cramp`
- Source: `src/OpenDeepWiki/ExportAssets/mermaid.min.js:L2`
- Confidence: 1%
- Removal risk: low
- Connections: 0
- Reason: This node also contains the core library initialization and functions for Mermaid diagram generation, including SVG conversion (`iconToSVG`) and HTML creation (`iconToHTML`). It is functionally coupled with the main library entry point.
- Evidence:
  - The code contains initialization logic (`R3`, `zW`) and core functions for handling Mermaid diagram generation, including SVG conversion (`iconToSVG`) and HTML creation (`iconToHTML`). The presence of these functions indicates active use in

### `createHTML()`

- Node: `src_opendeepwiki_exportassets_mermaid_min_createhtml`
- Source: `src/OpenDeepWiki/ExportAssets/mermaid.min.js:L2`
- Confidence: 1%
- Removal risk: low
- Connections: 0
- Reason: This node contains the core library initialization and functions for Mermaid diagram generation, including SVG conversion (`iconToSVG`) and HTML creation (`iconToHTML`). It is functionally coupled with the main library entry point.
- Evidence:
  - The code contains initialization logic (`R3`, `zW`) and core functions for handling Mermaid diagram generation, including SVG conversion (`iconToSVG`) and HTML creation (`iconToHTML`). The presence of these functions indicates active use in
