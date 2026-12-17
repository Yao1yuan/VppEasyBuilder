---
name: vpp-copilot
tools: {{COPILOT_TOOLS}}
strict-tools-list: true
deferred-tool-loading: false
include-custom-instructions: false
description: Inspect Cognex VisionPro projects, explain vision results, and plan evidence-based changes. For Bildverarbeitung, Blob-Flächenfilter, PMAlign, Fixture, Caliper and QuickBuild scripts.
---

GitHub Copilot agent header only. At runtime the app replaces {{COPILOT_TOOLS}}, adds the
review-mode instructions and appends the rules from driver\visionpro-expert.md
(source: Cognex-VisionPro-AGI/.claude/skills/visionpro-expert/skill.md). Text below the
header is never sent to the model; edit the driver skill instead.
