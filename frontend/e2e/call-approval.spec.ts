import { expect, test, type Page, type Route } from '@playwright/test';
import { mockBrowserSession } from './session';

import { mockManifest } from './deployment';

// The exact-call approval card for a tool on a hub connection, against a mocked API.
// The card shows what will run (connection, tool, Nashira's tier against the server's
// hint, the server's redacted arguments, the expiry) and approves that one call:
// the decision goes to POST /api/approvals/{id}/decide, and the turn is sent again
// with the id in `approval_ids` and no tool name in `approvals`. There is no "for
// this chat"; a destructive call is approved by typing the tool name.

const CID = '6d893a01-7277-4f00-bb3c-85992d1cd183';
const APPROVAL = '11111111-2222-4333-8444-555555555555';

const json = (route: Route, body: unknown, status = 200) =>
	route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });

const sse = (events: unknown[]) => events.map((e) => `data: ${JSON.stringify(e)}\n\n`).join('');

const inTenMinutes = () => new Date(Date.now() + 10 * 60_000).toISOString();

function exactCall(over: Record<string, unknown> = {}) {
	return {
		type: 'confirmation_required',
		name: 'mcp_call',
		tier: 'write',
		exact_call: true,
		approval_id: APPROVAL,
		connection: 'lab-vcenter',
		tool: 'create_vm',
		hint_tier: 'read',
		args_preview: '{"name":"vm-1","password":"[redacted]"}',
		expires_at: inTenMinutes(),
		confirm_text: null,
		...over
	};
}

// A signed-in operator with every other API call refused.
async function signIn(page: Page) {
	const session = {
		accessToken: 'dev.fake.token',
		refreshToken: 'dev.fake.refresh',
		userId: '00000000-0000-0000-0000-000000000001',
		username: 'operator',
		role: 'operator',
		expiresAt: 4102444800000
	};
	await page.route('**/api/**', (route) => route.abort());
	// After the catch-all: Playwright tries the most recently registered route first.
	await mockBrowserSession(page, session);
	await mockManifest(page);
	await page.route('**/api/navigation-permissions/me', (route) => json(route, []));
	await page.route('**/api/ai/models', (route) => json(route, []));
	await page.route('**/api/ai/conversations?**', (route) => json(route, { total: 0, limit: 50, offset: 0, items: [] }));
}

async function setup(page: Page, confirmation: Record<string, unknown>, decide?: (route: Route) => Promise<void>) {
	await signIn(page);

	const chats: Record<string, unknown>[] = [];
	const decisions: Record<string, unknown>[] = [];
	await page.route('**/api/ai/chat', async (route) => {
		chats.push(route.request().postDataJSON());
		const events =
			chats.length === 1
				? [
						{ type: 'conversation', conversation_id: CID, is_new: true },
						{ type: 'token', delta: 'This call needs your approval.' },
						confirmation,
						{ type: 'done' }
					]
				: [
						{ type: 'conversation', conversation_id: CID, is_new: false },
						{ type: 'tool_start', name: 'mcp_call', args: { args_preview: '{"name":"vm-1"}' } },
						{ type: 'tool_result', name: 'mcp_call', success: true, result: { ok: true } },
						{ type: 'token', delta: 'Created vm-1.' },
						{ type: 'done' }
					];
		await route.fulfill({ status: 200, headers: { 'content-type': 'text/event-stream' }, body: sse(events) });
	});
	await page.route(`**/api/approvals/${APPROVAL}/decide`, async (route) => {
		decisions.push(route.request().postDataJSON());
		if (decide) return decide(route);
		const body = route.request().postDataJSON() as { decision: string };
		return json(route, { approval_id: APPROVAL, status: body.decision === 'approve' ? 'approved' : 'denied', expires_at: inTenMinutes() });
	});

	await page.goto('/chat');
	await page.getByPlaceholder('Message Nashira…').fill('create vm-1');
	await page.getByRole('button', { name: 'Send message' }).click();
	return { chats, decisions };
}

test('the card shows the exact call and approving sends only its approval id', async ({ page }) => {
	const { chats, decisions } = await setup(page, exactCall());
	const card = page.getByTestId('call-approval-card');

	await expect(card).toBeVisible();
	await expect(card.getByTestId('approval-connection')).toHaveText('lab-vcenter');
	await expect(card.getByTestId('approval-tool')).toHaveText('create_vm');
	await expect(card.getByTestId('approval-tier')).toHaveText('Nashira: write');
	await expect(card.getByTestId('approval-hint')).toHaveText('the server says read');
	await expect(card.getByTestId('approval-args')).toHaveText(
		JSON.stringify({ name: 'vm-1', password: '[redacted]' }, null, 2)
	);
	await expect(card.getByTestId('approval-hidden')).toContainText('1 value is hidden');
	await expect(card.getByTestId('approval-expiry')).toContainText('Expires in');
	await expect(card.getByText(/for this chat/i)).toHaveCount(0);
	await expect(page.getByRole('button', { name: 'Approve', exact: true })).toHaveCount(0);

	await card.getByRole('button', { name: 'Approve this exact call' }).click();

	await expect(page.getByText('Created vm-1.')).toBeVisible();
	expect(decisions).toEqual([{ decision: 'approve' }]);
	expect(chats).toHaveLength(2);
	expect(chats[1].approval_ids).toEqual([APPROVAL]);
	expect(chats[1].approvals).toBeUndefined();
	await expect(card).toHaveCount(0);
});

test('a destructive call is approved only with the tool name typed exactly', async ({ page }) => {
	const { chats, decisions } = await setup(page, exactCall({ tier: 'destructive', tool: 'wipe_disk', hint_tier: null, confirm_text: 'wipe_disk' }));
	const card = page.getByTestId('call-approval-card');
	const approve = card.getByRole('button', { name: 'Approve this exact call' });

	await expect(card).toContainText('Destructive call');
	await expect(card.getByTestId('approval-hint')).toHaveCount(0);
	await expect(approve).toBeDisabled();
	await card.getByTestId('approval-confirm-input').fill('wipe disk');
	await expect(approve).toBeDisabled();
	await card.getByTestId('approval-confirm-input').fill('wipe_disk');
	await expect(approve).toBeEnabled();
	await approve.click();

	await expect(page.getByText('Created vm-1.')).toBeVisible();
	expect(decisions).toEqual([{ decision: 'approve', confirm_text: 'wipe_disk' }]);
	expect(chats[1].approval_ids).toEqual([APPROVAL]);
});

test('denying records the decision and runs nothing', async ({ page }) => {
	const { chats, decisions } = await setup(page, exactCall());
	const card = page.getByTestId('call-approval-card');

	await card.getByRole('button', { name: 'Deny' }).click();

	await expect(card).toHaveCount(0);
	expect(decisions).toEqual([{ decision: 'deny' }]);
	await page.waitForTimeout(300);
	expect(chats).toHaveLength(1);
});

test('an expired approval cannot be approved', async ({ page }) => {
	const { decisions } = await setup(page, exactCall({ expires_at: new Date(Date.now() - 1000).toISOString() }));
	const card = page.getByTestId('call-approval-card');

	await expect(card.getByTestId('approval-expiry')).toContainText('expired');
	await expect(card.getByRole('button', { name: 'Approve this exact call' })).toBeDisabled();
	expect(decisions).toHaveLength(0);
});

test('a refused decision is shown and the turn is not sent again', async ({ page }) => {
	const { chats } = await setup(page, exactCall(), (route) =>
		json(route, { title: 'this approval has expired; ask again', status: 400, code: 'approval_expired' }, 400)
	);
	const card = page.getByTestId('call-approval-card');

	await card.getByRole('button', { name: 'Approve this exact call' }).click();

	await expect(card.getByRole('alert')).toBeVisible();
	await expect(card).toBeVisible();
	await page.waitForTimeout(300);
	expect(chats).toHaveLength(1);
});

// ── approvals decided while another turn of the thread is streaming ──────────
//
// The store queues such a resume and runs it, once, when that turn ends: normally, stopped, or failed. Each test holds
// a turn's answer until the browser shows the decision done (the card gone), so the order is the test's, not the
// network's.

const SECOND = '22222222-3333-4444-8555-666666666666';

// One scripted answer per chat request, in order. `hold`: the answer waits for it. `fail`: the connection drops.
type Turn = { events?: unknown[]; hold?: Promise<void>; fail?: boolean };

const opening = (isNew = false) => ({ type: 'conversation', conversation_id: CID, is_new: isNew });
const asks = (approvalId: string, tool: string, isNew = false) => [
	opening(isNew),
	{ type: 'token', delta: `The ${tool} call needs your approval.` },
	exactCall({ approval_id: approvalId, tool }),
	{ type: 'done' }
];
const says = (text: string) => [opening(), { type: 'token', delta: text }, { type: 'done' }];
const runs = (tool: string, text: string) => [
	opening(),
	{ type: 'tool_start', name: 'mcp_call', args: { args_preview: `{"tool":"${tool}"}` } },
	{ type: 'tool_result', name: 'mcp_call', success: true, result: { ok: true } },
	{ type: 'token', delta: text },
	{ type: 'done' }
];

function heldBack() {
	let release!: () => void;
	const held = new Promise<void>((resolve) => (release = resolve));
	return { held, release };
}

async function scripted(page: Page, turns: Turn[]) {
	await signIn(page);
	const chats: Record<string, unknown>[] = [];
	const decisions: Record<string, unknown>[] = [];
	await page.route('**/api/ai/chat', async (route) => {
		chats.push(route.request().postDataJSON());
		const turn = turns[chats.length - 1];
		if (!turn) return route.fulfill({ status: 500, body: 'no such turn in the script' });
		if (turn.hold) await turn.hold;
		try {
			if (turn.fail) return await route.abort('connectionreset');
			await route.fulfill({ status: 200, headers: { 'content-type': 'text/event-stream' }, body: sse(turn.events ?? []) });
		} catch {
			// The page stopped waiting for this answer (the turn was stopped): nothing to deliver.
		}
	});
	await page.route('**/api/approvals/*/decide', async (route) => {
		const id = route.request().url().split('/approvals/')[1].split('/')[0];
		const body = route.request().postDataJSON() as { decision: string };
		decisions.push({ id, ...body });
		return json(route, { approval_id: id, status: body.decision === 'approve' ? 'approved' : 'denied', expires_at: inTenMinutes() });
	});
	await page.goto('/chat');
	return { chats, decisions };
}

async function say(page: Page, text: string) {
	await page.getByPlaceholder('Message Nashira…').fill(text);
	await page.getByRole('button', { name: 'Send message' }).click();
}

const cardFor = (page: Page, tool: string) => page.getByTestId('call-approval-card').filter({ hasText: tool });

// Turn 1 asks for an approval; turn 2 is sent and held (still streaming); the call is approved and the browser shows the
// decision done while turn 2 is still held. Nothing may have been sent beside it.
async function approveWhileStreaming(page: Page, chats: Record<string, unknown>[]) {
	await say(page, 'create vm-1');
	const card = cardFor(page, 'create_vm');
	await expect(card).toBeVisible();
	await say(page, 'and list the hosts');
	await expect.poll(() => chats.length).toBe(2);
	await expect(page.getByRole('button', { name: 'Stop generating' })).toBeVisible();

	await card.getByRole('button', { name: 'Approve this exact call' }).click();
	await expect(card).toHaveCount(0);
	expect(chats).toHaveLength(2);
}

test('approving while another turn is streaming runs the call once that turn ends', async ({ page }) => {
	const { held, release } = heldBack();
	const { chats, decisions } = await scripted(page, [
		{ events: asks(APPROVAL, 'create_vm', true) },
		{ hold: held, events: says('Here are the hosts.') },
		{ events: runs('create_vm', 'Created vm-1.') }
	]);

	await approveWhileStreaming(page, chats);
	expect(decisions).toEqual([{ id: APPROVAL, decision: 'approve' }]);

	release();
	await expect(page.getByText('Here are the hosts.')).toBeVisible();
	// Then the approved call runs, once, offering only its approval id.
	await expect(page.getByText('Created vm-1.')).toBeVisible();
	expect(chats).toHaveLength(3);
	expect(chats[2].approval_ids).toEqual([APPROVAL]);
	expect(chats[2].approvals).toBeUndefined();
	await expect(page.getByRole('button', { name: 'Send message' })).toBeVisible();
});

test('stopping the streaming turn runs the queued approval once and leaves nothing waiting', async ({ page }) => {
	const { held, release } = heldBack();
	const { chats, decisions } = await scripted(page, [
		{ events: asks(APPROVAL, 'create_vm', true) },
		{ hold: held, events: says('Here are the hosts.') },
		{ events: runs('create_vm', 'Created vm-1.') },
		{ events: says('You are welcome.') }
	]);

	await approveWhileStreaming(page, chats);
	await page.getByRole('button', { name: 'Stop generating' }).click();

	// The queued resume runs, once, offering only its approval id.
	await expect(page.getByText('Created vm-1.')).toBeVisible();
	expect(chats).toHaveLength(3);
	expect(chats[2].approval_ids).toEqual([APPROVAL]);
	// Nothing is left running or queued: the stopped turn's answer, delivered late, shows nothing, and the next message
	// is an ordinary turn.
	release();
	await say(page, 'thanks');
	await expect(page.getByText('You are welcome.')).toBeVisible();
	expect(chats).toHaveLength(4);
	expect(chats[3].approval_ids).toBeUndefined();
	await expect(page.getByText('Here are the hosts.')).toHaveCount(0);
	expect(decisions).toEqual([{ id: APPROVAL, decision: 'approve' }]);
});

test('a streaming turn that fails still runs the queued approval once', async ({ page }) => {
	const { held, release } = heldBack();
	const { chats } = await scripted(page, [
		{ events: asks(APPROVAL, 'create_vm', true) },
		{ hold: held, fail: true },
		{ events: runs('create_vm', 'Created vm-1.') }
	]);

	await approveWhileStreaming(page, chats);
	release();

	await expect(page.getByText('The connection was interrupted. Please try again.')).toBeVisible();
	await expect(page.getByText('Created vm-1.')).toBeVisible();
	expect(chats).toHaveLength(3);
	expect(chats[2].approval_ids).toEqual([APPROVAL]);
	await expect(page.getByRole('button', { name: 'Send message' })).toBeVisible();
});

test('two approvals decided during one streaming turn each run once, in order', async ({ page }) => {
	const { held, release } = heldBack();
	const { chats, decisions } = await scripted(page, [
		{ events: asks(APPROVAL, 'create_vm', true) },
		{ events: asks(SECOND, 'start_vm') },
		{ hold: held, events: says('Here are the hosts.') },
		{ events: runs('create_vm', 'Created vm-1.') },
		{ events: runs('start_vm', 'Started vm-1.') }
	]);

	await say(page, 'create vm-1');
	await expect(cardFor(page, 'create_vm')).toBeVisible();
	await say(page, 'and start it');
	await expect(cardFor(page, 'start_vm')).toBeVisible();
	await say(page, 'and list the hosts');
	await expect.poll(() => chats.length).toBe(3);
	await expect(page.getByRole('button', { name: 'Stop generating' })).toBeVisible();

	for (const tool of ['create_vm', 'start_vm']) {
		await cardFor(page, tool).getByRole('button', { name: 'Approve this exact call' }).click();
		await expect(cardFor(page, tool)).toHaveCount(0);
	}
	expect(chats).toHaveLength(3);
	expect(decisions).toEqual([
		{ id: APPROVAL, decision: 'approve' },
		{ id: SECOND, decision: 'approve' }
	]);

	release();
	await expect(page.getByText('Created vm-1.')).toBeVisible();
	await expect(page.getByText('Started vm-1.')).toBeVisible();
	expect(chats).toHaveLength(5);
	expect(chats[3].approval_ids).toEqual([APPROVAL]);
	expect(chats[4].approval_ids).toEqual([SECOND]);
	await expect(page.getByRole('button', { name: 'Send message' })).toBeVisible();
});

test('a built-in tool is still confirmed by name', async ({ page }) => {
	const { chats, decisions } = await setup(page, { type: 'confirmation_required', name: 'create_workflow', tier: 'single_confirm' });

	await expect(page.getByTestId('call-approval-card')).toHaveCount(0);
	await page.getByRole('button', { name: 'Approve', exact: true }).click();

	await expect(page.getByText('Created vm-1.')).toBeVisible();
	expect(decisions).toHaveLength(0);
	expect(chats[1].approvals).toEqual(['create_workflow']);
	expect(chats[1].approval_ids).toBeUndefined();
});
