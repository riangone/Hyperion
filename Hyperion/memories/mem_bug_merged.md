# Bug Records

## UI Layering & Rendering

1. **pinyin-runner.html Viewport Layering Bug** — Bottom buttons obscure the parkour character, preventing proper visibility of the game character.

2. **tone-theater.html CSS Specificity Bug** — ID selector `#stageScreen` (specificity 1,0,0) overrides `.screen` base class (specificity 0,1,0), causing hidden stage elements to always render and intercept click events.

3. **Planes Rendering TypeError** — `this.ctx.fill()` used instead of `ctx.fill()` causes TypeError on first frame due to incorrect context scope binding.

## Audio

4. **Pronunciation Bug** — Pinyin pronunciation is audible; Japanese kana and Korean alphabet pronunciation are not functional.

## Logic / Algorithm

5. **Kakuro CSP Generator Hang** — Hangs on 10×10 board with naive backtracking; requires MRV heuristic and forward checking for proper constraint propagation.

## Network

6. **Friend Invite Connection Failure** — TURN relay server is not running or port is blocked by firewall.
