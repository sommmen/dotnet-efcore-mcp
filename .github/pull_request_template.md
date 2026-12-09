<!--
Answer the reviewer's two questions: did this hit the goal, and how dangerous is
it to merge? Delete every section with nothing to say and every comment like
this one. Never write "None" or "N/A".
-->

<!-- Lead: one to three sentences, present tense, the system as subject. Say why the change exists ("so that ..") and what was wrong before. Bold the key term. -->

> [!IMPORTANT]
> <!-- Only what a reviewer must know before reading on, such as a new job, endpoint, consumer or command whose registration, schedule or route is missing or commented out. Otherwise delete this alert. -->

## Behaviour

<!-- Only when observable behaviour changed. Rows are situations, never files. -->

| Situation | Before | After |
|---|---|---|
| | | |

<!--
Optional Mermaid diagram, only when the shape is not obvious: at most two, at
most 12 nodes each, no double quotes inside a label.
-->

## Merge danger

<!--
One statement per risk, each starting with exactly one symbol, safeguards
nested beneath it as a list:
🟢 two-way door or contained blast radius · 🟡 narrow external effect ·
🟠 wide blast radius, or one-way only after first use ·
🔴 one-way door (data deleted or rewritten, outward writes that cannot be recalled) ·
🛡️ safeguard that limits the risk · 🔐 auth or permission boundary touched
-->

🟢 **Two-way door.**

## Review in this order

<!-- Core change first, housekeeping last. Name the file or area and say what to look at. -->

1.

## Evidence

<!--
One row per goal and per acceptance criterion. ✅ only for proof you ran or
saw: name the test methods that exist, or say what was checked by hand.
⚠️ for anything not verified. "Tests pass" alone is not evidence.
-->

| Goal | Proof |
|---|---|
| | |

<!--
Optional: <details><summary>..</summary> .. </details> for background that would
clutter the body, such as unrelated changes merged into the branch.
-->

## Verify after merge

<!-- Only when there is something a person should open after deploy and confirm. -->

<!-- Last: one line per reference, such as Closes #123 or Refs #456. -->
