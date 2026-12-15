<script lang="ts">
	// One integration's per-user restrictions, read from the integration's side.
	//
	// The same rows /admin/permissions edits one user at a time: default-allow,
	// opt-in-deny. A user with no row here follows their role; a row restricts what the
	// agent may do on this system on their behalf, and a row granting nothing denies it
	// outright. The question asked from an integration is "who is restricted on NetBox",
	// which the per-user screen can only answer one user at a time.
	import { page } from '$app/state';
	import { onMount } from 'svelte';
	import { getIntegration, type Integration } from '$lib/api/integrations.api';
	import { listUsers, type User } from '$lib/api/users.api';
	import { getTargetPermissions, setUserPermissions } from '$lib/api/permissions.api';
	import {
		PageHeader,
		Button,
		Badge,
		Checkbox,
		SearchInput,
		Alert,
		Spinner,
		EmptyState,
		ErrorState,
		toast
	} from '$lib/components/ui';
	import RoleGate from '$lib/components/auth/RoleGate.svelte';
	import SectionNav from '$lib/components/layout/SectionNav.svelte';
	import { ArrowLeft, RotateCcw } from 'lucide-svelte';

	type Row = { restricted: boolean; read: boolean; write: boolean; execute: boolean };

	const id = $derived(page.params.id ?? '');
	let integration = $state<Integration | null>(null);
	// The key the guard and the permission rows use for this integration.
	const key = $derived(integration ? `integration:${integration.slug}` : '');
	let users = $state<User[]>([]);
	let saved = $state<Record<string, Row>>({});
	let draft = $state<Record<string, Row>>({});
	let loading = $state(true);
	let error = $state<unknown>(null);
	let saving = $state(false);
	let query = $state('');
	let restrictedOnly = $state(false);

	const blank = (): Row => ({ restricted: false, read: false, write: false, execute: false });
	const same = (a: Row, b: Row) =>
		a.restricted === b.restricted &&
		(!a.restricted || (a.read === b.read && a.write === b.write && a.execute === b.execute));

	const dirty = $derived(users.filter((u) => draft[u.id] && saved[u.id] && !same(draft[u.id], saved[u.id])));
	const restrictedCount = $derived(users.filter((u) => draft[u.id]?.restricted).length);

	const visible = $derived(
		users.filter((u) => {
			if (restrictedOnly && !draft[u.id]?.restricted) return false;
			const q = query.trim().toLowerCase();
			return !q || u.username.toLowerCase().includes(q) || u.email.toLowerCase().includes(q);
		})
	);

	async function allUsers(): Promise<User[]> {
		const out: User[] = [];
		for (let offset = 0; ; offset += 100) {
			const res = await listUsers(100, offset);
			out.push(...res.items);
			if (res.items.length < 100 || out.length >= res.total) return out;
		}
	}

	async function load() {
		loading = true;
		error = null;
		try {
			const [i, us] = await Promise.all([getIntegration(id), allUsers()]);
			integration = i;
			const rows = await getTargetPermissions(`integration:${i.slug}`);
			users = us.filter((u) => u.isActive).sort((a, b) => a.username.localeCompare(b.username));
			const next: Record<string, Row> = {};
			for (const u of users) next[u.id] = blank();
			for (const r of rows) {
				if (!next[r.userId]) continue;
				next[r.userId] = { restricted: true, read: r.canRead, write: r.canWrite, execute: r.canExecute };
			}
			saved = next;
			draft = $state.snapshot(next) as Record<string, Row>;
		} catch (e) {
			error = e;
		} finally {
			loading = false;
		}
	}

	onMount(load);

	// Same starting point as Tool permissions: restricting leaves read on and takes
	// write and execute away, which is the restriction people almost always mean.
	function restrict(userId: string) {
		if (draft[userId].restricted) return;
		draft[userId] = saved[userId].restricted
			? { ...saved[userId] }
			: { restricted: true, read: true, write: false, execute: false };
	}

	function unrestrict(userId: string) {
		draft[userId] = blank();
	}

	function reset() {
		draft = $state.snapshot(saved) as Record<string, Row>;
	}

	async function save() {
		if (!key || dirty.length === 0) return;
		saving = true;
		const failed: string[] = [];
		for (const u of dirty) {
			const r = draft[u.id];
			try {
				await setUserPermissions(u.id, [
					{
						toolDomain: key,
						canRead: r.read,
						canWrite: r.write,
						canExecute: r.execute,
						inherit: !r.restricted
					}
				]);
				saved = { ...saved, [u.id]: $state.snapshot(r) as Row };
			} catch (e) {
				failed.push(u.username);
				toast.fromError(e, `Couldn't save ${u.username}`);
			}
		}
		saving = false;
		if (failed.length === 0) toast.success('Permissions saved');
	}
</script>

<svelte:head><title>Permissions · {integration?.name ?? 'Integration'} · Nashira</title></svelte:head>

<SectionNav id="integrations" />

<PageHeader
	title={integration ? `${integration.name} — permissions` : 'Integration permissions'}
	description="Restrict what the agent may do on this integration on a user's behalf. A user with no restriction follows their role."
>
	{#snippet actions()}
		<Button variant="ghost" href={`/admin/integrations?expand=${id}`}>
			<ArrowLeft size={15} />Back to integration
		</Button>
	{/snippet}
</PageHeader>

<RoleGate require="admin">
	{#snippet fallback()}
		<div class="ui-surface px-4 py-16 text-center text-sm text-surface-600-400">
			Administrator access is required for this area.
		</div>
	{/snippet}

	{#if error}
		<ErrorState {error} onRetry={load} />
	{:else if loading}
		<div class="flex justify-center py-12"><Spinner /></div>
	{:else}
		<div class="space-y-3">
			<Alert tone="neutral">
				Read, write and execute are what the agent's tools may do on
				<code>{key}</code>. These are the same restrictions as in
				<a class="underline" href="/admin/permissions">Tool permissions</a>, shown for this
				integration only. A restriction with nothing ticked denies the integration outright.
			</Alert>

			<div class="flex flex-wrap items-center gap-3">
				<div class="min-w-[16rem] flex-1">
					<SearchInput bind:value={query} placeholder="Search users" />
				</div>
				<Checkbox bind:checked={restrictedOnly} label={`Restricted only (${restrictedCount})`} />
			</div>

			{#if visible.length === 0}
				<div class="ui-surface">
					<EmptyState
						title={restrictedOnly ? 'Nobody is restricted on this integration' : 'No users match'}
						description={restrictedOnly ? 'Every user follows their role here.' : ''}
					/>
				</div>
			{:else}
				<ul class="ui-surface divide-y divide-surface-100-900">
					{#each visible as u (u.id)}
						{@const r = draft[u.id]}
						{@const denied = r.restricted && !r.read && !r.write && !r.execute}
						<li class="px-4 py-3">
							<div class="flex flex-wrap items-start gap-x-4 gap-y-2">
								<div class="min-w-0 flex-1">
									<div class="flex flex-wrap items-center gap-2">
										<span class="font-medium">{u.username}</span>
										<Badge>{u.role}</Badge>
										{#if denied}<Badge tone="error">denied</Badge>{/if}
										{#if !same(r, saved[u.id])}<Badge tone="primary">unsaved</Badge>{/if}
									</div>
									<div class="mt-0.5 text-xs text-surface-600-400">
										{u.email}{#if !r.restricted}{` · whatever the ${u.role} role allows`}{/if}
									</div>
								</div>

								<!-- Two states, as in Tool permissions: "the role decides" and "I have
								     decided" are different kinds of thing. -->
								<div class="flex shrink-0 items-center gap-1 rounded-lg bg-surface-100-900 p-1">
									<button
										type="button"
										class={`rounded-md px-2.5 py-1 text-xs transition ${
											!r.restricted
												? 'bg-surface-50-950 font-medium text-surface-950-50 shadow-sm'
												: 'text-surface-600-400 hover:text-surface-950-50'
										}`}
										onclick={() => unrestrict(u.id)}
									>
										Role default
									</button>
									<button
										type="button"
										class={`rounded-md px-2.5 py-1 text-xs transition ${
											r.restricted
												? 'bg-surface-50-950 font-medium text-surface-950-50 shadow-sm'
												: 'text-surface-600-400 hover:text-surface-950-50'
										}`}
										onclick={() => restrict(u.id)}
									>
										Restricted
									</button>
								</div>

								{#if r.restricted}
									<div class="flex shrink-0 items-center gap-3">
										<Checkbox bind:checked={draft[u.id].read} label="Read" />
										<Checkbox bind:checked={draft[u.id].write} label="Write" />
										<Checkbox bind:checked={draft[u.id].execute} label="Execute" />
									</div>
								{/if}
							</div>
						</li>
					{/each}
				</ul>
			{/if}

			<div
				class="ui-surface sticky bottom-4 flex flex-wrap items-center justify-between gap-3 px-4 py-3"
			>
				<span class="text-sm text-surface-600-400">
					{dirty.length === 0
						? 'No unsaved changes'
						: `${dirty.length} unsaved change${dirty.length === 1 ? '' : 's'}`}
				</span>
				<div class="flex gap-2">
					<Button variant="ghost" disabled={dirty.length === 0 || saving} onclick={reset}>
						<RotateCcw size={14} />Discard
					</Button>
					<Button variant="primary" loading={saving} disabled={dirty.length === 0} onclick={save}>
						Save
					</Button>
				</div>
			</div>
		</div>
	{/if}
</RoleGate>
