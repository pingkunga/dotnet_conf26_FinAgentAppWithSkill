# HowTo — Demo Script (EN / TH)

A start-to-finish runbook for demoing this project's 4 Agent Framework **Skills** (plus 3 bonus MCP
skills). Deep design rationale lives in [`docs/spec.md`](docs/spec.md) / [`CLAUDE.md`](CLAUDE.md) — this
file is only the "what to click / what to type" checklist.

**สรุป**: เอกสารนี้เป็นสคริปต์สำหรับสาธิตโปรเจกต์ ตั้งแต่การสตาร์ทระบบไปจนถึงการทดสอบ Skill ทั้ง 4 แบบ (บวก MCP skill
เสริมอีก 3 ตัว) พร้อม Prompt ตัวอย่างทั้งภาษาไทยและอังกฤษ

## What this demo shows

| # | Skill type | Feature | Triggered from |
|---|---|---|---|
| 1 | Class-based (`AgentClassSkill`) | Budgeting | `/Chat` |
| 2 | Inline (`AgentInlineSkill`, built per upload) | Receipt OCR | `/Receipts` |
| 3 | File-based (`SKILL.md` + `references/`) | Savings goals (guidance + exact math) | `/Chat`, `/Goals` |
| 4 | MCP-based (standing HTTP server, JWT bearer) | Monthly summary & advice | `/Chat` |

Plus 3 bonus MCP skills added later on the same server: `goals-progress`, `emergency-fund`,
`debt-payoff-strategies` (§6.5 below). Plus one more class-based skill, `exchange-rates` (§6.6 below),
added with multi-currency support. It is a second class-based skill, not a new skill type.

**เพิ่มเติม**: มี class-based skill ตัวที่สอง คือ `exchange-rates` (ดูอัตราแลกเปลี่ยน / แปลงสกุลเงิน) ซึ่งมาพร้อมกับการรองรับหลายสกุลเงิน

## Prerequisites

- .NET **10** SDK (`Directory.Build.props` pins `net10.0`)
- Docker Desktop (for the Postgres container)
- An LLM endpoint the app can reach. `src/FinanceApp.Web/appsettings.json` currently points at a local
  OpenAI-compatible endpoint (`AI:ENGINE_TYPE=OpenAI`, `AI:ENDPOINT=http://192.168.1.191:51234/v1`,
  `AI:MODEL_NAME=qwen/qwen3.5-9b`, `AI:SUPPORTS_VISION=true`) — edit the `AI` section (or override via
  env vars, same keys) to point at whatever Azure/OpenAI/Ollama/Gemini/Anthropic endpoint you actually
  have running.
- Python 3, **only** if you want to demo `savings-calculator`'s exact-math script path end to end. The
  app picks the interpreter by OS: `py` on Windows (install from python.org, not the Microsoft Store) and
  `python3` on Linux/Docker. The Web Docker image already includes it.
- Internet access, for the `exchange-rates` skill (it calls the free Frankfurter API, `api.frankfurter.dev`,
  no API key).

**ข้อกำหนดเบื้องต้น**: ต้องมี .NET 10 SDK, Docker Desktop, และปลายทาง LLM ที่เข้าถึงได้ตามค่าใน `appsettings.json`
(หรือแก้ค่า `AI:*` ให้ตรงกับของที่มี) ส่วน Python 3 จำเป็นเฉพาะตอนสาธิต skill คำนวณเป๊ะ (`savings-calculator`) —
บน Windows ใช้คำสั่ง `py` (ติดตั้งจาก python.org) บน Linux/Docker ใช้ `python3` และต้องต่ออินเทอร์เน็ตได้สำหรับ skill
`exchange-rates`

## Step 1 — Start Postgres

```bash
docker compose up postgres -d
```

## Step 2 — Start the MCP server (must be started FIRST — standing HTTP service, not auto-spawned)

```bash
dotnet run --project src/FinanceApp.McpServer
```

Confirm it's listening on `http://localhost:5299` (from `src/FinanceApp.McpServer/appsettings.json`).

**สำคัญ**: ต้องสตาร์ท MCP server ก่อน Web เสมอ เพราะเป็นบริการ HTTP แบบ standing service ไม่ได้ถูกสั่งรันอัตโนมัติจาก Web อีกต่อไป

## Step 3 — Start the Web app

```bash
dotnet run --project src/FinanceApp.Web
```

It auto-migrates the database on startup (`AUTO_MIGRATE`). Browse to `http://localhost:5000`
(or `https://localhost:7177`).

**เปิดเว็บ**: หลังรันแล้วไปที่ `http://localhost:5000` ระบบจะ migrate ฐานข้อมูลให้อัตโนมัติ

## Step 4 — Register & log in

1. Go to `/Account/Register`, create a user.
2. Log in at `/Account/Login`.

**ลงทะเบียนและเข้าสู่ระบบ**: ไปที่ `/Account/Register` เพื่อสร้างผู้ใช้ แล้วเข้าสู่ระบบที่ `/Account/Login`

## Step 5 — Seed a bit of data

First, set your **Preferred Currency** (USD / THB / EUR / GBP / JPY) on the Profile page,
`/Account/Manage`. The default is USD. Budget, transaction, and goal amounts, and the chat's replies, are
shown in this currency. For the Thai-baht prompts below, pick **THB**.

**ตั้งค่าสกุลเงิน**: ไปที่ `/Account/Manage` แล้วเลือก **Preferred Currency** (ค่าเริ่มต้นคือ USD) ถ้าจะใช้ Prompt
ภาษาไทยด้านล่างที่เป็นเงินบาท ให้เลือก **THB**

So the skills below have something real to talk about. The app always has these global categories
seeded (`SeedData.cs`, no setup needed): **Groceries, Dining, Transport, Utilities, Entertainment,
Income, Other, Savings**.

- `/Transactions` — add 2-3 transactions (e.g. an Income row, a Groceries expense, a Dining expense).
- `/Budgets` — set a monthly limit on **Groceries** (pick an amount your transactions above will get
  close to or over, so the budget-status skill has something interesting to report).
- `/Goals` — create a savings goal (e.g. "Car", target 300000, current amount 50000, monthly
  contribution 5000).

**เตรียมข้อมูลตัวอย่าง**: เพิ่มธุรกรรม 2-3 รายการที่ `/Transactions`, ตั้งงบที่หมวด **Groceries** ที่ `/Budgets`,
และสร้างเป้าหมายออมเงินที่ `/Goals` (หมวดหมู่พื้นฐานที่มีอยู่แล้วคือ Groceries, Dining, Transport, Utilities,
Entertainment, Income, Other, Savings)

## Step 6 — Demo each skill

For every prompt below, watch the **Activity Log** panel next to the chat (or inline on `/Receipts`) —
that's the proof the skill actually fired (see Step 7). A gated action may also show an **Approve /
Reject** card; click **Approve** to let it continue (governed by the `AutoApproveWrites` /
`AutoApproveExecuteScript` toggles on the Profile page, `/Account/Manage`).

### 6.1 Class-based skill — Budgeting (`/Chat`)

| # | Intent | Script | Thai prompt | English prompt |
|---|---|---|---|---|
| 1 | Budget status for one category | `check_budget_status` | เดือนนี้งบหมวด Groceries ของฉันเป็นยังไงบ้าง | How am I doing on my Groceries budget this month? |
| 2 | Overall budget check | `check_budget_status` | งบประมาณเดือนนี้เกินหมวดไหนบ้างไหม | Am I over budget in any category this month? |
| 3 | Record income | `top_up_funds` | วันนี้ได้เงินเดือน 30,000 บาท บันทึกให้หน่อย | I got my 30,000 THB salary today, please record it |
| 4 | Record an expense | `add_transaction` | เมื่อวานกินข้าวนอกบ้าน 450 บาท บันทึกในหมวด Dining | I spent 450 THB eating out yesterday, record it under Dining |
| 5 | Set a limit | `set_budget` | ตั้งงบหมวด Dining เดือนนี้ 4,000 บาท | Set my Dining budget to 4,000 THB for this month |
| 6 | Move budget between categories | `transfer_budget` | ช่วยโอนงบจากหมวด Entertainment ไปหมวด Groceries 500 บาท | Move 500 THB of budget from Entertainment to Groceries |
| 7 | List transactions | `list_transactions` | ขอดูรายการใช้จ่ายสัปดาห์นี้ | Show my transactions from this week |
| 8 | Contribute to a goal | `contribute_to_goal` | โอนเงินเข้าเป้าหมาย Car 2,000 บาท | Put 2,000 THB toward my Car goal |

Rows 3-6 and 8 write data, so expect an **Approve / Reject** card unless auto-approve is on. Row 6 also
shows the skill's clarifying question when the source category doesn't have enough headroom.

**หมายเหตุ**: ข้อ 3-6 และ 8 เป็นการเขียนข้อมูล จะมีการ์ด Approve/Reject ขึ้นมา (ยกเว้นเปิด auto-approve ไว้)

### 6.2 Inline skill — Receipt OCR (`/Receipts`)

Not prompt-driven — it's a click path:

1. Upload a receipt photo (`InputFile`, up to 10 MB).
2. Click **"Extract with AI"** (only shown while the receipt is still `Pending` and
   `AI:SUPPORTS_VISION` is `true`).
3. Watch the inline streaming response, Activity Log, and (if the write is gated) the Approve card.
4. If extraction isn't available (no vision model configured), use the manual-entry form instead —
   this is the designed fallback, not a bug.

**Receipt OCR**: อัปโหลดรูปใบเสร็จที่หน้า `/Receipts` แล้วกด **"Extract with AI"** ระบบจะดึงข้อมูล (ร้าน, ยอดเงิน,
วันที่, หมวดหมู่) ให้อัตโนมัติผ่านโมเดลที่รองรับภาพ ถ้าไม่มีโมเดลที่รองรับภาพ ให้กรอกข้อมูลด้วยตนเองแทน

### 6.3 File-based skills — Savings Goals (`/Chat`, `/Goals`)

Two cooperating skills: **`savings-goals`** (qualitative guidance) and **`savings-calculator`**
(exact math via a Python script). Try one prompt from each row to show both firing separately.

| # | Intent | Skill | Thai prompt | English prompt |
|---|---|---|---|---|
| 1 | Qualitative — is a goal realistic | `savings-goals` | เป้าหมายเงินเก็บซื้อรถของฉันสมเหตุสมผลไหม | Is my car savings goal realistic? |
| 2 | Qualitative — how to prioritize/afford | `savings-goals` | ถ้าเงินเดือนจำกัด ควรแบ่งเงินออมยังไงดี (แนว 50/30/20) | I have a tight budget — how should I split spending vs. saving (50/30/20)? |
| 3 | Exact math — projected balance | `savings-calculator` | ถ้าฉันเก็บเดือนละ 5000 บาท ดอกเบี้ย 3% ต่อปี อีก 24 เดือนจะมีเงินเท่าไหร่ | If I save 5,000 THB/month at 3% annual interest, how much will I have in 24 months? |
| 4 | Exact math — debt payoff | `savings-calculator` | ถ้าฉันมีหนี้ 50000 บาท จ่ายเดือนละ 3000 บาท ดอกเบี้ย 18% ต่อปี จะหมดหนี้กี่เดือน | If I owe 50,000 THB, pay 3,000/month, at 18% annual interest, how many months to pay it off? |

Also try the **`/Goals` → "Get guidance"** button on a goal row — it hands off to `/Chat` with the
input pre-filled (not auto-sent) from that goal's real data.

**เป้าหมายออมเงิน**: มี 2 skill ทำงานร่วมกัน — `savings-goals` (ให้คำแนะนำเชิงคุณภาพ) และ `savings-calculator`
(คำนวณตัวเลขแม่นยำด้วยสคริปต์ Python) ลองถามทั้งสองแบบเพื่อดูว่า skill คนละตัวถูกเรียกต่างกัน หรือกดปุ่ม
**"Get guidance"** ที่หน้า `/Goals` เพื่อส่งต่อไปยัง `/Chat` พร้อมข้อความที่กรอกไว้ล่วงหน้า

### 6.4 MCP-based skill — Monthly Summary & Advice (`/Chat`)

| # | Intent | Thai prompt | English prompt |
|---|---|---|---|
| 1 | Current month summary | เดือนนี้การเงินฉันเป็นยังไงบ้าง | How did I do financially this month? |
| 2 | Named month summary | สรุปการเงินเดือนสิงหาคม 2026 ให้หน่อย | Give me a spending summary for August 2026. |

This resolves to the MCP resource `summary-<year>-<month>` (e.g. `summary-2026-09`), computed live
from the same Postgres database. If the MCP server isn't running, this skill is simply absent from the
Activity Log — the app doesn't crash (graceful degradation, see Troubleshooting).

**สรุปรายเดือน**: ดึงข้อมูลจาก MCP server แบบเรียลไทม์ ถ้าไม่ได้สตาร์ท MCP server ไว้ skill นี้จะหายไปเฉยๆ
โดยแอปจะไม่ล่ม (เป็นการออกแบบไว้)

### 6.5 Bonus MCP skills

Added later on the same MCP server, same standing-service mechanism as 6.4.

| # | Skill | Thai prompt | English prompt |
|---|---|---|---|
| 1 | `goals-progress` — live status of every goal | เป้าหมายออมเงินของฉันไปถึงไหนแล้วบ้าง | Am I on track with my savings goals? |
| 2 | `emergency-fund` — sizing/where to keep it | ควรมีเงินสำรองฉุกเฉินเท่าไหร่ และควรเก็บไว้ที่ไหน | How much should I keep for emergencies, and where should I keep it? |
| 3 | `debt-payoff-strategies` — which debt to pay off first | ควรจ่ายหนี้แบบ avalanche หรือ snowball ดี | Should I use the avalanche or snowball method to pay off my debts? |

### 6.6 Class-based skill #2 — Exchange rates (`/Chat`)

`exchange-rates` (`ExchangeRateSkill`) looks up live rates from the Frankfurter API. It reads no user
data, and its scripts are read-only, so no Approve card appears. Supported codes are ISO 4217 (USD, THB,
EUR, GBP, JPY, ...).

| # | Intent | Script | Thai prompt | English prompt |
|---|---|---|---|---|
| 1 | Current rate | `get_exchange_rate` | ตอนนี้ 1 USD เท่ากับกี่บาท | What's the USD to THB exchange rate right now? |
| 2 | Convert an amount | `convert_amount` | 100 ยูโรเป็นเงินบาทเท่าไหร่ | Convert 100 EUR to THB |
| 3 | Combined with budgeting | `convert_amount` + `check_budget_status` | ค่าอาหาร 50 USD เป็นเงินบาทเท่าไหร่ และยังอยู่ในงบหมวด Dining ไหม | A 50 USD dinner is how much in THB, and does it still fit my Dining budget? |

Row 3 is a good one to show two skills in one turn: the Activity Log should show both `exchange-rates`
and `budgeting` loading.

**อัตราแลกเปลี่ยน**: skill `exchange-rates` ดึงอัตราแลกเปลี่ยนสดจาก Frankfurter API (ไม่ต้องใช้ API key) ไม่ได้อ่านข้อมูลผู้ใช้
จึงไม่มีการ์ด Approve ข้อ 3 เหมาะสำหรับโชว์ว่า agent เรียก 2 skill ในคำถามเดียว

## Step 7 — How to verify a skill actually fired

Don't judge by the reply text alone — the model could answer from general knowledge without ever
touching your data. Check the **Activity Log** panel for entries like:

```
load_skill          -> e.g. "budgeting", "exchange-rates", "savings-goals", "savings-calculator"
read_skill_resource  -> e.g. "summary-2026-09", "current" (goals-progress)
run_skill_script     -> e.g. "scripts/project-savings.py", "check_budget_status", "convert_amount"
```

An **Approve / Reject** card appearing mid-stream means a gated action (a write, or a script
execution) is waiting on you — click **Approve** to let the skill finish.

**การยืนยันว่า skill ทำงานจริง**: อย่าดูแค่คำตอบที่ได้ ให้ดูที่แผง Activity Log ว่ามีการเรียก `load_skill` /
`read_skill_resource` / `run_skill_script` จริงหรือไม่ และถ้ามีการ์ด Approve/Reject ขึ้นมา ให้กด Approve
เพื่อให้ทำงานต่อ

## Optional — Data isolation demo

Register a **second** user, add a few transactions/goals under it, and confirm:

- Neither user's CRUD pages (`/Transactions`, `/Budgets`, `/Goals`, `/Receipts`) ever show the other
  user's rows.
- Chat prompts under one user's session never return the other user's data — including if you try
  phrasing that guesses at the other user's data.
- The monthly-summary / goals-progress MCP skills, tried from both sessions, return only each user's
  own figures.

**สาธิตการแยกข้อมูลผู้ใช้**: ลงทะเบียนผู้ใช้คนที่สอง เพิ่มข้อมูลแยกกัน แล้วยืนยันว่าไม่มีข้อมูลของอีกฝ่ายรั่วไหลไปยังอีกฝ่าย
ไม่ว่าจะผ่านหน้า CRUD หรือผ่านแชท

## Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| Monthly-summary / goals-progress / emergency-fund / debt-payoff skills never appear in chat | `FinanceApp.McpServer` wasn't started, or `Mcp:BaseUrl` is wrong | Start it first (Step 2); check it's reachable at the configured `Mcp:BaseUrl` |
| "Extract with AI" button missing on `/Receipts` | `AI:SUPPORTS_VISION` is `false`, or the configured model isn't vision-capable | Set `AI:SUPPORTS_VISION=true` and point at a vision-capable model, or use manual entry |
| `savings-calculator` prompts fail/error | The Python interpreter isn't on PATH for the process running `FinanceApp.Web`: `py` on Windows, `python3` on Linux/Docker | Windows: install Python from python.org (includes `py`). Exit code **9009** / "Python was not found" means you hit the Microsoft Store alias stub. Linux: install `python3` |
| `exchange-rates` replies "couldn't fetch the exchange rate" | No outbound internet, or `api.frankfurter.dev` is unreachable | Check network/proxy. The skill deliberately refuses to guess a rate |
| Amounts show `$` when you expected `฿` | Preferred Currency is still the default (USD) | Change it on `/Account/Manage` |
| Chat looks "stuck" after a skill call | A gated action is waiting for approval | Look for the Approve/Reject card and click Approve |
| Login/Register page looks broken only after a moment (not on first load) | Known MudBlazor/Blazor Server render-mode interaction (see `docs/spec.md` section 7) — already fixed in this codebase | Should not occur; if it does, hard-refresh and report it |
