<script lang="ts">
	// An exact-call approval for a tool on a hub connection. It shows what will run:
	// the connection, the tool, Nashira's tier (and the server's own hint when it
	// differs), the server's redacted canonical arguments and when the approval
	// expires. Approving covers this call only: there is no "for this chat", and a
	// destructive call is approved by typing the tool name.
	import { onDestroy } from 'svelte';
	import type { ExactCallApproval } from '$lib/stores/chat.svelte';
	import { Button } from '$lib/components/ui';
	import { ShieldAlert } from 'lucide-svelte';

	let {
		call,
		deciding = false,
		error,
		ondecide
	}: {
		call: ExactCallApproval;
		deciding?: boolean;
		error?: string;
		ondecide?: (approve: boolean, confirmText?: string) => void;
	} = $props();

	const destructive = $derived(call.tier === 'destructive');
	const hintDiffers = $derived(!!call.hintTier && call.hintTier !== call.tier);

	let typed = $state('');
	const confirmed = $derived(!destructive || (!!call.confirmText && typed === call.confirmText));

	// The expiry is the server's; the card only stops offering what can no longer be used.
	let now = $state(Date.now());
	const timer = setInterval(() => (now = Date.now()), 1000);
	onDestroy(() => clearInterval(timer));
	const expiresAt = $derived(Date.parse(call.expiresAt));
	const expired = $derived(Number.isFinite(expiresAt) && now >= expiresAt);
	const remaining = $derived(
		Number.isFinite(expiresAt) ? Math.max(0, Math.round((expiresAt - now) / 1000)) : null
	);

	function formatRemaining(seconds: number): string {
		const m = Math.floor(seconds / 60);
		const s = seconds % 60;
		return m > 0 ? `${m} min ${s.toString().padStart(2, '0')} s` : `${s} s`;
	}
</script>

<div
	class="rounded-lg border p-3 {destructive
		? 'border-error-500/50 bg-error-500/10'
		: 'border-warning-500/40 bg-warning-500/10'}"
	role="group"
	aria-label="Approve this exact call"
	data-testid="call-approval-card"
>
	<div class="flex items-start gap-2">
		<ShieldAlert
			size={16}
			class="mt-0.5 shrink-0 {destructive ? 'text-error-500' : 'text-warning-500'}"
		/>
		<div class="min-w-0 flex-1 space-y-1.5">
			<div class="text-sm font-medium text-surface-900-100">
				{destructive ? 'Destructive call: approve this exact call?' : 'Approve this exact call?'}
			</div>
			<div class="text-xs text-surface-600-400">
				<span class="font-medium text-surface-800-200" data-testid="approval-tool">{call.tool}</span>
				on
				<span class="font-medium text-surface-800-200" data-testid="approval-connection"
					>{call.connection}</span
				>
			</div>
			<div class="flex flex-wrap items-center gap-2 text-xs">
				<span
					class="rounded px-1.5 py-0.5 font-medium {destructive
						? 'bg-error-500/20 text-error-700-300'
						: 'bg-warning-500/20 text-warning-700-300'}"
					data-testid="approval-tier">Nashira: {call.tier}</span
				>
				{#if hintDiffers}
					<span class="text-surface-600-400" data-testid="approval-hint"
						>the server says {call.hintTier}</span
					>
				{/if}
			</div>
			<pre
				class="max-h-48 overflow-auto rounded bg-surface-100-900 p-2 font-mono text-[11px] whitespace-pre-wrap break-all text-surface-700-300"
				data-testid="approval-args">{call.argsPreview}</pre>
			<div class="text-xs text-surface-600-400" data-testid="approval-expiry">
				{#if expired}
					This approval has expired. Ask the assistant again.
				{:else if remaining !== null}
					Expires in {formatRemaining(remaining)}. It covers this call only.
				{/if}
			</div>
			{#if destructive && call.confirmText && !expired}
				<label class="block text-xs text-surface-700-300">
					Type <code class="font-mono font-medium">{call.confirmText}</code> to approve
					<input
						class="input mt-1 w-full rounded border border-surface-300-700 bg-surface-50-950 px-2 py-1 font-mono text-xs"
						autocomplete="off"
						spellcheck="false"
						bind:value={typed}
						data-testid="approval-confirm-input"
					/>
				</label>
			{/if}
			{#if error}
				<div class="text-xs text-error-700-300" role="alert">{error}</div>
			{/if}
		</div>
	</div>
	<div class="mt-2 flex justify-end gap-2">
		<Button size="sm" variant="ghost" disabled={deciding} onclick={() => ondecide?.(false)}>Deny</Button>
		<Button
			size="sm"
			variant={destructive ? 'danger' : 'primary'}
			disabled={deciding || expired || !confirmed}
			onclick={() => ondecide?.(true, destructive ? typed : undefined)}
		>
			Approve this exact call
		</Button>
	</div>
</div>
