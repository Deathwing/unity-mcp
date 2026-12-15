# Encounter and economy simulation

`unity_balance` simulates a turn-based encounter model offline. A call with `{}` runs 2,000 seeded campaigns through five example levels. Supply a project-relative `modelPath` to measure a game's tuning. The built-in example and custom models use the same `arena-v1` rules.

```json
{
  "name": "Arena",
  "startingWallet": 10,
  "turnLimit": 40,
  "damageSpread": 0.15,
  "levels": [{
    "name": "Courtyard",
    "player": {"health":100,"damage":15,"accuracy":0.9,"critChance":0.15,"critMultiplier":1.5},
    "enemy": {"health":85,"damage":12,"accuracy":0.8},
    "entryCost": 4,
    "winReward": 10,
    "lossReward": 1,
    "stipend": 0
  }]
}
```

In each round both actors roll accuracy, critical hits and uniform damage variation. A fair coin selects who attacks first. A defeated actor loses its attack. A timeout counts as a non-win and receives the loss reward. Every trial simulates combat at every level, including when that campaign cannot afford entry. This makes win rates comparable across economy variants.

Each campaign carries its wallet across levels. At each level it receives the stipend, then purchases one encounter when it can cover the entry cost. A funded encounter pays out the win or loss reward and the campaign advances. An unfunded encounter generates no reward. Costs and rewards use whole coins.

```json
{
  "modelPath":"Tests/Balance/arena.json",
  "trials":5000,
  "seed":42,
  "variants":[{"name":"lowerToll","entryCost":0.75},{"name":"tougherEnemies","enemyHealth":1.15}],
  "minWinRate":0.45,
  "maxLockoutRate":0.1
}
```

Variants independently multiply player damage, enemy health, entry costs and rewards relative to the baseline. Each trial and level has its own RNG stream shared across variants. Re-running the same model, seed, trial count and tuning produces the same numerical results. The model fingerprint and all resolved inputs accompany the full JSON evidence.

The difficulty curve reports win rates, mean turns and capped fights. The economy curve includes affordability, income and spending per campaign and wallet percentiles. Win and lockout rates include pointwise 95% Wilson intervals. A gate crosses its threshold only when the interval clears it. An overlapping interval yields `uncertain`. These intervals quantify sampling variability in the supplied model. Validate model assumptions against playtest telemetry before changing the game's tuning.

Up to 64 levels and eight variants share a two-million-encounter and 80-million-round budget. The MCP response shows the first twelve levels of each variant. The project-relative `evidencePath` contains every level, model parameters and result. Restart the MCP server to load the tool.
