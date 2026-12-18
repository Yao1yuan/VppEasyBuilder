# VisionPro Copilot — Overview

[中文版](OVERVIEW.zh-CN.md) · [Deutsch](OVERVIEW.de.md)

**An AI assistant that helps vision engineers build and adjust Cognex VisionPro inspections by simply describing what they want.**

---

## The problem

Setting up a VisionPro inspection takes a lot of manual work: clicking through QuickBuild, searching for the right property among hundreds of nested settings, wiring tools together, and writing C# scripts. Much of this is routine, but it still needs an experienced engineer and a lot of time.

## What the Copilot does

Open a VisionPro project (`.vpp`) and describe the task in English or German. The UI follows the Windows display language (German, otherwise English). Chat can inspect the saved project but cannot run the job or overwrite the original.

**Example:**

> **You:** Keep only blobs with an area of at least 50.5 in the selected coordinate space of “Spot”.
>
> **Copilot:** The proposed area filter includes 50.5. “Greater than 50.5” would exclude it. Connectivity cleanup stays unchanged.

Select **Run offline trial** to compare both settings on the Blob tool's saved input. Review counts, measured areas and the trial image. **Save** replaces the file and keeps a backup. **Cancel** discards the trial. **Undo** restores the previous version if no other changes intervened.

Things you can ask for:

- **Explain** an existing project — what each tool does and how they are connected
- **Review an area filter** — set a minimum on an existing Blob tool without changing other filters or a compatible upper bound
- **Diagnose links and scripts** — explain terminals, execution order and possible causes of errors
- **Look at results** — send a result image to the assistant and ask why a part was rejected

The VisionPro editor stays visible in the same window, so you always see what the assistant changed.

## How it works (in short)

```
   You  ──►  Copilot app  ──►  AI model  ──►  VisionPro driver  ──►  your .vpp project
                 ▲                               │
                 └──────── updated project ◄─────┘
```

1. **The app** shows your VisionPro project and a chat window.
2. **The AI model** understands your request and decides what to do.
3. **The driver** separates inspection from an explicitly approved trial.
4. **The offline manual** provides sources for API signatures and procedures.

## Why it can be trusted

- **It checks before it acts.** The assistant must look at the real project settings before changing anything, and must look up VisionPro functions in the official documentation before using them.
- **Chat cannot approve a change.** Only the desktop review panel can start a trial or save it.
- **Conflict detection** prevents replacing a project when the editor or file has changed.

## What you need

- A Windows PC with **Cognex VisionPro** installed and licensed
- The Copilot app and its driver
- **GitHub Copilot CLI**, signed in with an account that has Copilot access

## Current status

The review workflow supports four changes on existing tools: Blob minimum area, Blob hard threshold, PMAlign accept threshold and Caliper contrast threshold. A change is refused if the setting has no effect in the tool's current mode or is set by a connection. The assistant can explain other changes but cannot apply them. A single-image trial does not validate the whole job.

## Good to know

- **Use a trusted working copy.** Opening a VisionPro project can initialize embedded scripts.
- **Data leaves your PC.** Your requests, the project structure and any images you send go to a cloud AI model. Please check with information security before using confidential production data.
- **Search in English or German** using terms such as “area” or “Mindestfläche”. Keep exact API names unchanged.

---

For technical details (architecture, build instructions, tool reference), see [README.md](README.md).
