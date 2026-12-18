# B7 — Heurística de tier: falsos "read" en tools MCP

**Contexto:** auditoría de `feature/hybrid-p1` (commit 755b51b, 15-dic-2026), hallazgo B7 (severidad baja, explotación "plausible"). El commit de correcciones `d499421` resolvió el resto de la auditoría pero **no** tocó este punto. Este documento registra el análisis y el arreglo aplicado.

## Qué es la heurística

`TierHeuristic` (`nashira_backend/Services/Ai/Enforcement/TierHeuristic.cs`) es la primera estimación de riesgo de una herramienta, de forma determinista y sin creerle al servidor. Clasifica en `Read` / `Write` / `Destructive`. El tier decide cuánta fricción (aprobación) se pide antes de ejecutar.

- **Operaciones API** (`ForApiOperation`): se guían por el método HTTP (GET/HEAD/OPTIONS = read, DELETE = destructive, resto = write). El método es una señal confiable que controla Nashira a través del spec.
- **Tools MCP** (`ForMcpTool` → `FromWords`): no hay método HTTP. Solo se cuenta con el **nombre y la descripción que reporta el propio servidor MCP**. El orden de decisión es:
  1. Palabra destructiva en nombre o descripción → `Destructive`.
  2. Palabra de escritura en el nombre → `Write`.
  3. La **primera** palabra del nombre es un verbo de lectura **y** la descripción no trae verbo de escritura → `Read`.
  4. Cualquier otra cosa → `Write`.

## El problema (B7)

El paso 2 revisa **todas** las palabras del nombre contra la lista `WriteWords`. Por lo tanto, un verbo peligroso que **no esté en la lista** se escapa:

- `lookup_and_refund`: `refund` no estaba en `WriteWords`; la primera palabra `lookup` sí es verbo de lectura y la descripción no tenía verbo de escritura → se clasificaba como **`Read`**.

Consecuencia: una tool que hace un reembolso (o invita, comparte, reenvía, factura…) pasaba con fricción de lectura. A la lista le faltaban, entre otros: `charge`, `refund`, `invite`, `share`, `forward`, `reply`.

## El arreglo aplicado (Opción A)

Como el paso 2 ya escanea todas las palabras del nombre, basta con **completar las listas de verbos**. No sirve una regla tipo "cualquier palabra no-lectura → escritura", porque rompería nombres legítimos como `list_devices` (`devices` es sustantivo, no verbo).

Cambios en `TierHeuristic.cs`:

- `WriteWords` += dinero y facturación (`charge`, `refund`, `capture`, `void`, `chargeback`, `payout`, `withdraw`, `deposit`, `wire`, `remit`, `bill`, `invoice`, `subscribe`, `unsubscribe`), mensajería y difusión (`invite`, `share`, `forward`, `reply`, `broadcast`, `comment`, `dm`, `dispatch`) y cuentas/accesos/orquestación (`escalate`, `impersonate`, `promote`, `demote`, `provision`, `deprovision`, `enqueue`, `schedule`).
- `DestructiveWords` += `expire`, `quarantine`.

Tests añadidos en `nashira_backend.Tests/Security/Integrations/ToolManifestAndTierTests.cs`:

| Nombre | Esperado |
|---|---|
| `lookup_and_refund` | Write |
| `get_invoice_and_charge` | Write |
| `search_then_share` | Write |
| `list_users_and_invite` | Write |
| `get_ticket` (desc: "…forwards it…") | Write |
| `list_devices` | Read (no se rompe) |
| `get_balance` | Read (no se rompe) |

## Riesgo residual y recomendación futura (Opción B)

Esto cierra los casos conocidos, pero la debilidad de fondo permanece: un verbo peligroso que **nadie haya listado** todavía se infiere como lectura. Como el nombre y la descripción de una tool MCP los controla el servidor (que puede ser hostil), lo más robusto sería que **una tool MCP nunca se infiera como lectura**: por defecto `Write`, y que `Read` sea una decisión explícita del admin al revisar el manifiesto (el override a la baja ya existe).

No se aplicó la Opción B porque tiene costo de usabilidad: cada tool de lectura (`get_*`, `list_*`) pediría aprobación de escritura la primera vez hasta que un admin la marque como lectura. Queda como decisión del equipo según cuánto pese el escenario de un servidor MCP malicioso. Las operaciones API no se ven afectadas (su método HTTP es señal confiable).

## Estado

- Severidad: baja.
- Resuelto para los casos reportados con la Opción A.
- Pendiente de decisión: adoptar o no la Opción B como endurecimiento adicional.
