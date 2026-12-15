<script lang="ts">
	import { page } from '$app/state';
	import { onMount, tick } from 'svelte';
	import { ApiError, errorMessage } from '$lib/api/client';
	import {
		listIntegrations,
		createIntegration,
		updateIntegration,
		deleteIntegration,
		checkIntegration,
		syncActions,
		listActions,
		getIntegrationBundle,
		attachIntegrationSpec,
		attachIntegrationSkill,
		createIntegrationBundle,
		updateAction,
		testAction,
		type ActionTestResult,
		type IntegrationBundle,
		type StagedSkill,
		type StagedSpec,
		type Integration,
		type IntegrationPayload,
		type IntegrationAction,
		type IntegrationStatus
	} from '$lib/api/integrations.api';
	import {
		PageHeader,
		Button,
		Modal,
		Badge,
		IconButton,
		Input,
		Select,
		Textarea,
		CodeEditor,
		KeyValueRows,
		Checkbox,
		Alert,
		Spinner,
		Tabs,
		EmptyState,
		ErrorState,
		confirm,
		toast,
		type Tone
	} from '$lib/components/ui';
	import RoleGate from '$lib/components/auth/RoleGate.svelte';
	import AuthFields from '$lib/components/auth/AuthFields.svelte';
	import CredentialPicker from '$lib/components/credential/CredentialPicker.svelte';
	import {
		emptyDraft,
		methodForCredential,
		missingMaterial,
		HTTP_CREDENTIAL_METHODS,
		type AuthDraft
	} from '$lib/auth/draft';
	import type { Credential } from '$lib/api/credentials.api';
	import {
		Plus,
		Pencil,
		Trash2,
		Activity,
		RefreshCw,
		Upload,
		ChevronDown,
		FileCode2,
		BookOpen,
		Plug,
		Play,
		Shield
	} from 'lucide-svelte';
	import SectionNav from '$lib/components/layout/SectionNav.svelte';

	let items = $state<Integration[]>([]);
	let loading = $state(true);
	let error = $state<unknown>(null);

	// One integration open at a time: its row expands in place into the edit form,
	// its skills and specs and its action catalog, so everything about one external
	// system is on one surface instead of behind four icon buttons and three modals.
	let expanded = $state<string | null>(null);

	// Per-row busy state, so one probe's spinner doesn't disable every other row.
	let checkingId = $state<string | null>(null);
	let syncingId = $state<string | null>(null);

	// Lazily loaded on expand, kept per integration so re-opening a row is instant.
	let actionsMap = $state<Record<string, IntegrationAction[]>>({});
	let actionsLoading = $state<Record<string, boolean>>({});
	let bundleMap = $state<Record<string, IntegrationBundle>>({});
	let bundleLoading = $state<Record<string, boolean>>({});

	// ─── Form ─────────────────────────────────────────────────────────────
	// Auth is edited as a source ("where do the credentials come from") plus either a
	// stored credential or typed fields. The JSON editor stays as an escape hatch for
	// shapes the typed form does not cover.
	type AuthSource = 'none' | 'stored' | 'custom' | 'json';
	type Form = {
		name: string;
		type: string;
		description: string;
		baseUrl: string;
		authSource: AuthSource;
		authMethod: string;
		draft: AuthDraft;
		credentialId: string;
		credential: Credential | null;
		authConfig: string;
		headers: string;
		verifySsl: boolean;
		allowPrivate: boolean;
		healthPath: string;
		enabled: boolean;
	};

	function blankForm(): Form {
		return {
			name: '',
			type: '',
			description: '',
			baseUrl: '',
			authSource: 'none',
			// `token` rather than `none`, matching Flow Weaver's form. Almost every
			// integration authenticates, and the Django REST Framework APIs this tool
			// talks to most use the "Token" scheme.
			authMethod: 'token',
			draft: emptyDraft(),
			credentialId: '',
			credential: null,
			authConfig: '',
			headers: '',
			verifySsl: true,
			allowPrivate: false,
			healthPath: '',
			enabled: true
		};
	}

	function formFrom(i: Integration): Form {
		// The non-secret knobs ARE returned, so the form shows what is configured
		// instead of making the user remember that NetBox needs the "Token" prefix —
		// and re-submits them unchanged when the edit was about something else. Typed
		// secrets are not: pre-filling a placeholder would let an unrelated edit
		// overwrite the real value with the placeholder.
		const draft = emptyDraft();
		if (i.authShape) {
			draft.prefix = i.authShape.prefix ?? '';
			draft.header = i.authShape.header ?? '';
			draft.username = i.authShape.username ?? '';
			draft.tokenUrl = i.authShape.tokenUrl ?? '';
			draft.clientId = i.authShape.clientId ?? '';
			draft.scope = i.authShape.scope ?? '';
		}
		return {
			name: i.name,
			type: i.type,
			description: i.description ?? '',
			baseUrl: i.baseUrl,
			authSource: i.authCredentialId
				? 'stored'
				: i.authMethod && i.authMethod !== 'none'
					? 'custom'
					: 'none',
			authMethod: i.authMethod || 'none',
			draft,
			credentialId: i.authCredentialId ?? '',
			credential: null,
			authConfig: '',
			headers: i.headers ?? '',
			verifySsl: i.verifySsl,
			allowPrivate: i.allowPrivateNetwork,
			healthPath: i.healthCheckPath ?? '',
			enabled: i.enabled
		};
	}

	function payloadOf(f: Form): IntegrationPayload {
		const stored = f.authSource === 'stored';
		return {
			name: f.name.trim(),
			type: f.type.trim(),
			description: f.description,
			baseUrl: f.baseUrl.trim(),
			authMethod: f.authSource === 'none' ? 'none' : f.authMethod,
			authDraft: f.draft,
			authCredentialId: stored ? f.credentialId : '',
			authConfigOverride: f.authSource === 'json' ? f.authConfig : null,
			headers: f.headers,
			verifySsl: f.verifySsl,
			allowPrivateNetwork: f.allowPrivate,
			healthCheckPath: f.healthPath,
			enabled: f.enabled
		};
	}

	function validateForm(f: Form, isEdit: boolean): string | null {
		if (!f.name.trim()) return 'Name is required.';
		if (!f.baseUrl.trim()) return 'Base URL is required.';
		if (f.authSource === 'stored' && !f.credentialId)
			return 'Pick a credential, or choose another source.';
		// Named here rather than arriving as a 400 — or worse, as an anonymous request
		// the upstream answers with a 401 that looks like a bad password.
		return f.authSource === 'custom'
			? missingMaterial('integration', f.authMethod, f.draft, false, isEdit)
			: null;
	}

	const authSourceOptions = [
		{ value: 'none', label: 'No authentication' },
		{ value: 'stored', label: 'Use a stored credential' },
		{ value: 'custom', label: 'Enter credentials here' },
		{ value: 'json', label: 'Advanced: edit the JSON' }
	];

	// Inline edit form for the open row.
	let editForm = $state<Form>(blankForm());
	let editSaving = $state(false);
	let editError = $state('');

	// Create modal.
	let modalOpen = $state(false);
	let createForm = $state<Form>(blankForm());
	let saving = $state(false);
	let formError = $state('');

	// Picking a credential preselects the scheme it implies, which is right almost
	// always and still overridable — NetBox needs the "Token" scheme on what is
	// otherwise an ordinary token credential.
	$effect(() => {
		if (createForm.authSource === 'stored' && createForm.credential) {
			createForm.authMethod = methodForCredential('integration', createForm.credential.authMethod);
		}
	});
	$effect(() => {
		if (editForm.authSource === 'stored' && editForm.credential) {
			editForm.authMethod = methodForCredential('integration', editForm.credential.authMethod);
		}
	});

	// Skills and specs staged for a NEW integration. They exist only in the browser
	// until Create is pressed, and then go up with the integration in a single
	// transaction — an integration is a base URL until a spec gives it operations, so
	// creating them separately means a failure halfway leaves something half-wired.
	type ModalTab = 'integration' | 'specs' | 'skills';
	// priority is text here because the shared Input is a string field; it is coerced
	// once on submit rather than fought with on every keystroke.
	type StagedSkillRow = { name: string; content: string; priority: string };
	let modalTab = $state<ModalTab>('integration');
	let stagedSkills = $state<StagedSkillRow[]>([]);
	let stagedSpecs = $state<StagedSpec[]>([]);
	let newSkillInput = $state<HTMLInputElement | null>(null);
	let newSpecInput = $state<HTMLInputElement | null>(null);

	// Attach dialog for an existing integration: an upload takes effect immediately.
	let attachOpen = $state(false);
	let attachKind = $state<'spec' | 'skill'>('spec');
	let attachFor = $state<Integration | null>(null);
	let attaching = $state(false);
	let attachError = $state('');
	// Set when the collision is with a GLOBAL skill or spec, which is the one case a
	// button can resolve. A name owned by another integration is not offered, because
	// taking it would strip it from there without anyone being asked.
	let adoptable = $state<'skill' | 'spec' | null>(null);

	let specApi = $state('');
	let specContent = $state('');
	let skillName = $state('');
	let skillContent = $state('');
	let specInput = $state<HTMLInputElement | null>(null);
	let skillInput = $state<HTMLInputElement | null>(null);

	function statusTone(s: IntegrationStatus): Tone {
		if (s === 'healthy') return 'success';
		if (s === 'degraded') return 'warning';
		if (s === 'unreachable') return 'error';
		return 'neutral';
	}

	const dotClass: Record<Tone, string> = {
		success: 'bg-success-500',
		warning: 'bg-warning-500',
		error: 'bg-error-500',
		primary: 'bg-primary-500',
		neutral: 'bg-surface-400-600'
	};

	async function load() {
		loading = items.length === 0;
		error = null;
		try {
			items = (await listIntegrations()).items;
		} catch (e) {
			error = e;
		} finally {
			loading = false;
		}
	}

	// onMount, not $effect: load() reads `items`, and an effect would re-run on
	// every refresh it causes.
	onMount(() => {
		void load().then(openDeepLink);
	});

	// `?expand=<id>` opens that integration and scrolls to it — once per
	// navigation, so collapsing it afterwards is not fought.
	async function openDeepLink() {
		const id = page.url.searchParams.get('expand');
		if (!id || !items.some((i) => i.id === id)) return;
		if (expanded !== id) toggleExpand(id);
		await tick();
		document
			.querySelector<HTMLElement>(`[data-integration-row="${id}"]`)
			?.scrollIntoView({ behavior: 'smooth', block: 'start' });
	}

	async function loadActions(id: string) {
		actionsLoading = { ...actionsLoading, [id]: true };
		try {
			actionsMap = { ...actionsMap, [id]: (await listActions(id)).items };
		} catch (e) {
			actionsMap = { ...actionsMap, [id]: [] };
			toast.fromError(e, "Couldn't load the action catalog");
		} finally {
			actionsLoading = { ...actionsLoading, [id]: false };
		}
	}

	async function loadBundle(id: string) {
		bundleLoading = { ...bundleLoading, [id]: true };
		try {
			bundleMap = { ...bundleMap, [id]: await getIntegrationBundle(id) };
		} catch (e) {
			bundleMap = { ...bundleMap, [id]: { skills: [], specs: [] } };
			toast.fromError(e, "Couldn't load this integration's skills and specs");
		} finally {
			bundleLoading = { ...bundleLoading, [id]: false };
		}
	}

	function toggleExpand(id: string) {
		if (expanded === id) {
			expanded = null;
			return;
		}
		const i = items.find((x) => x.id === id);
		if (!i) return;
		expanded = id;
		editForm = formFrom(i);
		editError = '';
		if (!actionsMap[id]) void loadActions(id);
		if (!bundleMap[id]) void loadBundle(id);
	}

	// ─── Create ───────────────────────────────────────────────────────────
	function openCreate() {
		formError = '';
		createForm = blankForm();
		modalTab = 'integration';
		stagedSkills = [];
		stagedSpecs = [];
		modalOpen = true;
	}

	// Multiple files at once: a spec catalogue is normally a directory, and picking
	// them one at a time is the thing that made people give up and use three screens.
	async function onNewSpecFiles(e: Event) {
		const input = e.target as HTMLInputElement;
		for (const file of Array.from(input.files ?? [])) {
			stagedSpecs = [
				...stagedSpecs,
				{
					api: file.name
						.replace(/\.(ya?ml|json)$/i, '')
						.toLowerCase()
						.replace(/[^a-z0-9_-]/g, '-'),
					content: await file.text()
				}
			];
		}
		// Cleared so picking the same file again still fires change.
		input.value = '';
	}

	async function onNewSkillFiles(e: Event) {
		const input = e.target as HTMLInputElement;
		for (const file of Array.from(input.files ?? [])) {
			stagedSkills = [
				...stagedSkills,
				{ name: file.name.replace(/\.(md|markdown|txt)$/i, ''), content: await file.text(), priority: '100' }
			];
		}
		input.value = '';
	}

	function removeStagedSpec(i: number) {
		stagedSpecs = stagedSpecs.filter((_, n) => n !== i);
	}

	function removeStagedSkill(i: number) {
		stagedSkills = stagedSkills.filter((_, n) => n !== i);
	}

	// Returns the tab to jump to, so a validation failure on a tab the user cannot
	// currently see does not read as nothing happening.
	function validateStaged(): ModalTab | null {
		for (const sp of stagedSpecs) {
			const api = sp.api.trim().toLowerCase();
			if (!api) {
				formError = 'Every spec needs an api name.';
				return 'specs';
			}
			if (!/^[a-z0-9_-]+$/.test(api)) {
				formError = `"${sp.api}" is not a valid api name — lowercase letters, digits, underscore, hyphen.`;
				return 'specs';
			}
			if (!sp.content.trim()) {
				formError = `Spec "${api}" is empty.`;
				return 'specs';
			}
		}
		const apis = stagedSpecs.map((sp) => sp.api.trim().toLowerCase());
		const dupApi = apis.find((a, i) => apis.indexOf(a) !== i);
		if (dupApi) {
			formError = `Two specs use the api name "${dupApi}".`;
			return 'specs';
		}

		for (const sk of stagedSkills) {
			if (!sk.name.trim()) {
				formError = 'Every skill needs a name.';
				return 'skills';
			}
			if (!sk.content.trim()) {
				formError = `Skill "${sk.name}" is empty.`;
				return 'skills';
			}
		}
		const names = stagedSkills.map((sk) => sk.name.trim());
		const dupName = names.find((n, i) => names.indexOf(n) !== i);
		if (dupName) {
			formError = `Two skills use the name "${dupName}".`;
			return 'skills';
		}
		return null;
	}

	async function create() {
		const invalid = validateForm(createForm, false);
		if (invalid) {
			formError = invalid;
			modalTab = 'integration';
			return;
		}
		const badTab = validateStaged();
		if (badTab) {
			modalTab = badTab;
			return;
		}
		formError = '';
		saving = true;
		try {
			let createdId: string | null = null;
			if (stagedSkills.length > 0 || stagedSpecs.length > 0) {
				// One transaction: if a spec fails to parse, no integration is left
				// behind for someone to find and wonder about.
				const skills: StagedSkill[] = stagedSkills.map((sk) => ({
					name: sk.name,
					content: sk.content,
					// A blank or non-numeric box means "no opinion", which is the same
					// thing the server would default to.
					priority: Number.parseInt(sk.priority, 10) || 100
				}));
				const r = await createIntegrationBundle(payloadOf(createForm), skills, stagedSpecs);
				createdId = r.integration.id;
				toast.success(`Integration "${r.integration.name}" created`, {
					description: `${r.specsCreated} spec(s), ${r.skillsCreated} skill(s), ${r.actionsCreated} action(s) catalogued`
				});
			} else {
				const created = await createIntegration(payloadOf(createForm));
				createdId = created?.id ?? null;
				toast.success('Integration created');
			}
			modalOpen = false;
			await load();
			// Land on what was just made, open, so the next step (a spec, a skill, a
			// test) is right there.
			if (createdId && items.some((i) => i.id === createdId)) {
				expanded = null;
				toggleExpand(createdId);
			}
		} catch (e) {
			// Onto the form rather than only a toast: with three tabs the toast can be
			// the only clue, and it says nothing about which tab to go back to.
			formError = errorMessage(e);
			toast.fromError(e, 'Failed to save the integration');
		} finally {
			saving = false;
		}
	}

	// ─── Edit (inline) ────────────────────────────────────────────────────
	async function saveEdit(i: Integration) {
		const invalid = validateForm(editForm, true);
		if (invalid) {
			editError = invalid;
			return;
		}
		editError = '';
		editSaving = true;
		try {
			await updateIntegration(i.id, payloadOf(editForm));
			toast.success('Integration updated');
			await load();
			// Re-read what the server kept, so the secret fields go back to blank
			// ("keep what is saved") instead of holding what was just typed.
			const fresh = items.find((x) => x.id === i.id);
			if (fresh && expanded === i.id) editForm = formFrom(fresh);
		} catch (e) {
			editError = errorMessage(e);
			toast.fromError(e, 'Failed to save the integration');
		} finally {
			editSaving = false;
		}
	}

	async function remove(i: Integration) {
		const ok = await confirm({
			title: 'Delete integration?',
			message: `"${i.name}" and its ${i.actionCount} catalogued action(s) will be removed. Specs linked to it keep working only if they carry their own base URL and credentials.`,
			tone: 'danger',
			confirmLabel: 'Delete'
		});
		if (!ok) return;
		try {
			await deleteIntegration(i.id);
			items = items.filter((x) => x.id !== i.id);
			if (expanded === i.id) expanded = null;
			toast.success('Integration deleted');
		} catch (e) {
			toast.fromError(e, "Couldn't delete the integration");
		}
	}

	async function check(i: Integration) {
		checkingId = i.id;
		try {
			const h = await checkIntegration(i.id);
			if (h.status === 'healthy') toast.success(`${i.name}: healthy (${h.elapsedMs} ms)`);
			else toast.error(`${i.name}: ${h.error ?? h.status}`);
			await load();
		} catch (e) {
			toast.fromError(e, "Couldn't reach the integration");
		} finally {
			checkingId = null;
		}
	}

	async function sync(i: Integration) {
		syncingId = i.id;
		try {
			const r = await syncActions(i.id);
			if (r.specCount === 0) {
				toast.error(`${i.name} has no API specs linked to it — load one below first.`);
			} else {
				toast.success(
					`${i.name}: +${r.created} new, ${r.updated} updated, ${r.disappeared} retired from ${r.specCount} spec(s)`
				);
			}
			await Promise.all([load(), loadActions(i.id)]);
		} catch (e) {
			toast.fromError(e, "Couldn't sync the action catalog");
		} finally {
			syncingId = null;
		}
	}

	// ─── Attach skill / spec ──────────────────────────────────────────────
	function openAttach(i: Integration, kind: 'spec' | 'skill') {
		attachFor = i;
		attachKind = kind;
		attachError = '';
		adoptable = null;
		specApi = '';
		specContent = '';
		skillName = '';
		skillContent = '';
		attachOpen = true;
	}

	// The filename is the natural identity of both: a spec uploaded as netbox.yaml is
	// the `netbox` api the agent addresses, and a skill file keeps its own name. Only
	// prefilled when the field is still empty, so a deliberate name is never clobbered.
	async function onSpecPick(e: Event) {
		const file = (e.target as HTMLInputElement).files?.[0];
		if (!file) return;
		specContent = await file.text();
		if (!specApi.trim()) {
			specApi = file.name
				.replace(/\.(ya?ml|json)$/i, '')
				.toLowerCase()
				.replace(/[^a-z0-9_-]/g, '-');
		}
		(e.target as HTMLInputElement).value = '';
	}

	async function onSkillPick(e: Event) {
		const file = (e.target as HTMLInputElement).files?.[0];
		if (!file) return;
		skillContent = await file.text();
		if (!skillName.trim()) skillName = file.name.replace(/\.(md|markdown|txt)$/i, '');
		(e.target as HTMLInputElement).value = '';
	}

	async function attachSpec(adopt = false) {
		const target = attachFor;
		if (!target) return;
		const apiName = specApi.trim().toLowerCase();
		adoptable = null;
		if (!apiName) {
			attachError = 'An api name is required — it is what the agent passes to discover_operations.';
			return;
		}
		if (!/^[a-z0-9_-]+$/.test(apiName)) {
			attachError = 'The api name takes lowercase letters, digits, underscore and hyphen only.';
			return;
		}
		if (!specContent.trim()) {
			attachError = 'Upload or paste the OpenAPI document.';
			return;
		}
		attachError = '';
		attaching = true;
		try {
			const r = await attachIntegrationSpec(target.id, apiName, specContent, adopt);
			// The action counts are the point: the spec saving is not what the admin
			// came for, the catalog changing is.
			toast.success(`${r.spec.api} attached`, {
				description: `${r.spec.operationCount} operation(s), ${r.created} action(s) added, ${r.updated} updated`
			});
			attachOpen = false;
			// Row counts (specs, actions) are stale now.
			await Promise.all([loadBundle(target.id), loadActions(target.id), load()]);
		} catch (e) {
			attachError = errorMessage(e);
			if (conflictCode(e) === 'spec_api_global') adoptable = 'spec';
		} finally {
			attaching = false;
		}
	}

	async function attachSkill(adopt = false) {
		const target = attachFor;
		if (!target) return;
		const name = skillName.trim();
		adoptable = null;
		if (!name) {
			attachError = 'A skill name is required.';
			return;
		}
		if (!skillContent.trim()) {
			attachError = 'Upload or paste the skill markdown.';
			return;
		}
		attachError = '';
		attaching = true;
		try {
			await attachIntegrationSkill(target.id, name, skillContent, undefined, adopt);
			toast.success(`${name} attached`, { description: 'It joins the agent prompt on the next turn.' });
			attachOpen = false;
			await loadBundle(target.id);
		} catch (e) {
			attachError = errorMessage(e);
			if (conflictCode(e) === 'skill_name_global') adoptable = 'skill';
		} finally {
			attaching = false;
		}
	}

	// The server names the collision it hit. Only the "belongs to nobody" ones are
	// resolvable from here, so the code is what decides whether to offer a button or
	// just report the problem.
	function conflictCode(e: unknown): string | null {
		const body = e instanceof ApiError ? (e.body as { code?: string } | undefined) : undefined;
		return body?.code ?? null;
	}

	// ─── Edit one action ──────────────────────────────────────────────────
	// What an admin curates on a catalogued action. Method and path are the spec's —
	// a re-sync would overwrite them — so they are shown, not edited.
	let actionEditOpen = $state(false);
	let actionEditFor = $state<{ integrationId: string; action: IntegrationAction } | null>(null);
	let actionForm = $state({ name: '', description: '', category: '', readOnly: false, enabled: true });
	let actionSaving = $state(false);
	let actionError = $state('');

	function openActionEdit(integrationId: string, a: IntegrationAction) {
		actionEditFor = { integrationId, action: a };
		actionForm = {
			name: a.name,
			description: a.description ?? '',
			category: a.category ?? '',
			readOnly: a.readOnly,
			enabled: a.enabled
		};
		actionError = '';
		actionEditOpen = true;
	}

	async function saveActionEdit() {
		const target = actionEditFor;
		if (!target) return;
		if (!actionForm.name.trim()) {
			actionError = 'Name is required.';
			return;
		}
		actionSaving = true;
		actionError = '';
		try {
			const updated = await updateAction(target.integrationId, target.action.id, {
				name: actionForm.name.trim(),
				description: actionForm.description,
				category: actionForm.category.trim(),
				readOnly: actionForm.readOnly,
				enabled: actionForm.enabled
			});
			actionsMap = {
				...actionsMap,
				[target.integrationId]: (actionsMap[target.integrationId] ?? []).map((x) =>
					x.id === updated.id ? updated : x
				)
			};
			actionEditOpen = false;
			toast.success('Action updated');
		} catch (e) {
			actionError = errorMessage(e);
		} finally {
			actionSaving = false;
		}
	}

	// ─── Test one action ──────────────────────────────────────────────────
	// Fires the action once through the same handler a workflow step uses, so a
	// pass here is a pass there. It is a real call: a POST creates, a DELETE deletes.
	let testOpen = $state(false);
	let testFor = $state<{ integration: Integration; action: IntegrationAction } | null>(null);
	let testParams = $state('');
	let testQuery = $state('');
	let testBody = $state('');
	let testRunning = $state(false);
	let testError = $state('');
	let testResult = $state<ActionTestResult | null>(null);

	const testMutates = $derived(
		!!testFor && !testFor.action.readOnly && testFor.action.method.toUpperCase() !== 'GET'
	);

	function openTest(integration: Integration, a: IntegrationAction) {
		testFor = { integration, action: a };
		// Prefill one key per {placeholder} in the path, so the shape to fill in is
		// visible instead of discovered from a "needs params for 'id'" error.
		const names = [...a.path.matchAll(/\{([^}]+)\}/g)].map((m) => m[1]);
		testParams = names.length
			? JSON.stringify(Object.fromEntries(names.map((n) => [n, ''])), null, 2)
			: '';
		testQuery = '';
		testBody = '';
		testError = '';
		testResult = null;
		testOpen = true;
	}

	function parseObject(label: string, raw: string): Record<string, unknown> | null {
		const t = raw.trim();
		if (!t) return null;
		let v: unknown;
		try {
			v = JSON.parse(t);
		} catch (e) {
			throw new Error(`${label}: ${(e as Error).message}`);
		}
		if (v === null || typeof v !== 'object' || Array.isArray(v))
			throw new Error(`${label} must be a JSON object.`);
		return v as Record<string, unknown>;
	}

	async function runTest() {
		const target = testFor;
		if (!target || testRunning) return;
		testError = '';
		let params: Record<string, unknown> | null;
		let query: Record<string, unknown> | null;
		let body: unknown = undefined;
		try {
			params = parseObject('Path params', testParams);
			query = parseObject('Query', testQuery);
			if (testBody.trim()) {
				try {
					body = JSON.parse(testBody);
				} catch (e) {
					throw new Error(`Body: ${(e as Error).message}`);
				}
			}
		} catch (e) {
			testError = (e as Error).message;
			return;
		}
		testRunning = true;
		testResult = null;
		try {
			testResult = await testAction(target.integration.id, target.action.id, { params, query, body });
		} catch (e) {
			testError = errorMessage(e);
		} finally {
			testRunning = false;
		}
	}

	function pretty(v: unknown): string {
		if (v === undefined || v === null) return '';
		if (typeof v === 'string') return v;
		return JSON.stringify(v, null, 2);
	}

	// The command palette's create action lands here with ?new=1.
	$effect(() => {
		if (page.url.searchParams.get('new') === '1' && !modalOpen) openCreate();
	});
</script>

<svelte:head><title>Integrations · Nashira</title></svelte:head>

<!-- The integration's own fields, shared by the create modal and the inline edit. -->
{#snippet fields(f: Form, isEdit: boolean)}
	<div class="grid gap-3 sm:grid-cols-2">
		<Input label="Name" bind:value={f.name} required />
		<Input label="Type" bind:value={f.type} hint="e.g. netbox, servicenow, awx" />
	</div>
	<div class="grid gap-3 sm:grid-cols-2">
		<Input label="Base URL" bind:value={f.baseUrl} required hint="Absolute http(s) URL" />
		<Input
			label="Health check path"
			bind:value={f.healthPath}
			hint="Optional, e.g. /api/status. Blank probes the base URL."
		/>
	</div>
	<Textarea label="Description" bind:value={f.description} rows={2} />

	<fieldset class="ui-surface space-y-3 rounded-lg p-3">
		<legend class="px-1 text-sm font-medium">Authentication</legend>

		<Select label="Credentials" bind:value={f.authSource} options={authSourceOptions} />

		{#if f.authSource === 'stored'}
			<CredentialPicker
				bind:value={f.credentialId}
				bind:selected={f.credential}
				label="Stored credential"
				emptyLabel="— pick a credential —"
				allowedMethods={HTTP_CREDENTIAL_METHODS}
				showMethod
				hint="Managed in Operate → Vault. The secret never leaves the server."
			/>
			{#if f.credential}
				<AuthFields dialect="integration" bind:method={f.authMethod} bind:draft={f.draft} shapeOnly />
			{/if}
		{:else if f.authSource === 'custom'}
			<AuthFields dialect="integration" bind:method={f.authMethod} bind:draft={f.draft} editing={isEdit} />
		{:else if f.authSource === 'json'}
			<CodeEditor
				label="Auth config"
				language="json"
				bind:value={f.authConfig}
				rows={7}
				hint={isEdit
					? 'Leave blank to keep the stored credentials. Values may be ${secret:secret:<name>:value} references.'
					: 'JSON. Values may be ${secret:secret:<name>:value} references so the secret itself stays in the secret store.'}
			/>
			<p class="text-xs text-surface-600-400">
				Methods: <code>token</code>, <code>bearer</code>, <code>basic</code>, <code>api_key</code>,
				<code>oauth2_client_credentials</code>. Example:
				<code>{'{"method":"token","token":"${secret:secret:netbox-api-token:value}","prefix":"Token"}'}</code>
			</p>
		{/if}

		{#if isEdit && f.authSource === 'custom'}
			<p class="text-xs text-surface-600-400">
				Stored credentials are never returned by the API. Leave the secret fields blank to keep
				what is saved.
			</p>
		{/if}
	</fieldset>

	<!-- Rows rather than a JSON editor: adding one header should not require typing
	     braces, and a stray comma should not be the difference between a saved
	     integration and a 400. What is stored is still the JSON object. -->
	<KeyValueRows
		label="Static headers"
		bind:value={f.headers}
		keyPlaceholder="Header"
		valuePlaceholder="Value"
		addLabel="Add header"
		hint="Optional, non-secret. Authorization is ignored here — it belongs to auth config."
	/>

	<div class="flex flex-wrap gap-4 pt-1">
		<Checkbox bind:checked={f.enabled} label="Enabled" />
		<Checkbox bind:checked={f.verifySsl} label="Verify TLS certificate" />
		<Checkbox bind:checked={f.allowPrivate} label="Allow private network" />
	</div>

	{#if !f.verifySsl}
		<Alert tone="warning">
			TLS verification is off. Traffic to this integration — credentials included — can be
			intercepted. Only for appliances behind a private CA.
		</Alert>
	{/if}
	{#if f.allowPrivate}
		<Alert tone="warning">
			This integration may reach private (RFC-1918) addresses. Loopback and the cloud metadata
			address stay blocked regardless.
		</Alert>
	{/if}
{/snippet}

<SectionNav id="integrations" />

<PageHeader
	title="Integrations"
	description="External systems Nashira calls. An API spec or prompt skill linked to an integration inherits its base URL and credentials."
>
	{#snippet actions()}
		<RoleGate require="admin">
			<Button variant="primary" onclick={openCreate}><Plus size={15} />New integration</Button>
		</RoleGate>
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
	{:else if items.length === 0}
		<div class="ui-surface">
			<EmptyState
				title="No integrations yet"
				description="Register an external system to give the agent and your workflows its operations."
			>
				{#snippet actions()}
					<Button variant="primary" onclick={openCreate}><Plus size={15} />New integration</Button>
				{/snippet}
			</EmptyState>
		</div>
	{:else}
		<div class="space-y-2">
			{#each items as row (row.id)}
				{@const isOpen = expanded === row.id}
				<div class="ui-surface scroll-mt-20" data-integration-row={row.id}>
					<button
						type="button"
						class="flex h-12 w-full items-center justify-between gap-3 px-4 text-left transition-colors hover:bg-surface-100-900/60 {isOpen
							? 'rounded-t-[inherit]'
							: 'rounded-[inherit]'}"
						aria-expanded={isOpen}
						onclick={() => toggleExpand(row.id)}
					>
						<div class="flex min-w-0 items-center gap-3">
							<span
								class="h-2 w-2 shrink-0 rounded-full {dotClass[statusTone(row.status)]}"
								title={row.status}
							></span>
							<span class="truncate font-medium">{row.name}</span>
							{#if row.type}<Badge tone="primary">{row.type}</Badge>{/if}
							{#if !row.enabled}<Badge tone="warning">disabled</Badge>{/if}
							<code class="hidden truncate text-xs text-surface-600-400 sm:inline">{row.baseUrl}</code>
						</div>
						<div class="flex shrink-0 items-center gap-3">
							<span class="hidden text-xs text-surface-600-400 md:inline">
								{row.actionCount} action{row.actionCount === 1 ? '' : 's'} · {row.specCount}
								spec{row.specCount === 1 ? '' : 's'}
							</span>
							<ChevronDown
								size={14}
								class="text-surface-600-400 transition-transform {isOpen ? 'rotate-180' : ''}"
							/>
						</div>
					</button>

					{#if isOpen}
						<div class="space-y-5 border-t border-surface-200-800 px-4 py-4">
							<!-- Identity and state at a glance, then what can be done to it. -->
							<div class="flex flex-wrap items-center justify-between gap-3">
								<div class="flex flex-wrap items-center gap-2 text-xs text-surface-600-400">
									<Badge tone={statusTone(row.status)}>{row.status}</Badge>
									<code>{row.slug}</code>
									<span aria-hidden="true">·</span>
									<Badge tone={row.hasCredentials ? 'neutral' : 'warning'}>{row.authMethod}</Badge>
									{#if row.authCredentialName && row.hasInlineCredentials}
										<!-- Both are configured and the inline value wins, so the linked
										     credential is decoration. Without saying so, rotating that
										     credential looks like it should work and silently does not. -->
										<span
											class="text-warning-600-400"
											title="This integration stores its own secret in auth_config, which takes precedence over the linked credential '{row.authCredentialName}'. Clear it from auth_config to use the credential."
										>
											inline secret overrides {row.authCredentialName}
										</span>
									{:else if row.authCredentialName}
										<span title="Stored credential">via {row.authCredentialName}</span>
									{:else if !row.hasCredentials && row.authMethod !== 'none'}
										<span class="text-warning-600-400">credentials not set</span>
									{/if}
								</div>
								<div class="flex flex-wrap gap-2">
									<Button size="sm" variant="secondary" loading={checkingId === row.id} onclick={() => check(row)}>
										{#if checkingId !== row.id}<Activity size={14} />{/if}Test connection
									</Button>
									<Button size="sm" variant="secondary" loading={syncingId === row.id} onclick={() => sync(row)}>
										{#if syncingId !== row.id}<RefreshCw size={14} />{/if}Sync actions
									</Button>
									<Button size="sm" variant="secondary" href={`/admin/integrations/${row.id}/permissions`}>
										<Shield size={14} />Permissions
									</Button>
									<Button size="sm" variant="danger" onclick={() => remove(row)}>
										<Trash2 size={14} />Delete
									</Button>
								</div>
							</div>

							{#if row.lastCheckError}
								<Alert tone="error">Last check: {row.lastCheckError}</Alert>
							{/if}

							<!-- Edit -->
							<section class="ui-surface space-y-3 rounded-lg p-4">
								<h3 class="inline-flex items-center gap-1.5 text-xs font-semibold uppercase tracking-wide text-surface-600-400">
									<Pencil size={12} /> Edit integration
								</h3>
								{@render fields(editForm, true)}
								{#if editError}<Alert tone="error">{editError}</Alert>{/if}
								<div class="flex justify-end">
									<Button variant="primary" loading={editSaving} onclick={() => saveEdit(row)}>Save</Button>
								</div>
							</section>

							<!-- Skills & specs scoped to this integration -->
							<section>
								<div class="mb-2 flex flex-wrap items-center justify-between gap-2">
									<h3 class="inline-flex items-center gap-1.5 text-xs font-semibold uppercase tracking-wide text-surface-600-400">
										<FileCode2 size={12} /> Skills &amp; API specs
									</h3>
									<div class="flex items-center gap-2">
										<Button size="sm" variant="secondary" onclick={() => openAttach(row, 'skill')}>
											<BookOpen size={14} />Load skill
										</Button>
										<Button size="sm" variant="primary" onclick={() => openAttach(row, 'spec')}>
											<FileCode2 size={14} />Load spec
										</Button>
									</div>
								</div>
								{#if bundleLoading[row.id] && !bundleMap[row.id]}
									<div class="flex justify-center py-4"><Spinner size="sm" /></div>
								{:else}
									{@const bundle = bundleMap[row.id] ?? { skills: [], specs: [] }}
									{#if bundle.specs.length === 0 && bundle.skills.length === 0}
										<p class="text-sm text-surface-600-400">
											No scoped skills or specs yet. <em>Load spec</em> attaches an OpenAPI document and
											materializes its operations as the actions below; a skill tells the agent how this
											particular system behaves.
										</p>
									{:else}
										<div class="grid gap-3 md:grid-cols-2">
											<div class="space-y-1">
												<div class="flex items-center justify-between text-[11px] uppercase tracking-wide text-surface-600-400">
													<span>API specs</span>
													<a class="normal-case tracking-normal underline hover:text-primary-700-300" href={`/admin/specs?integration=${row.id}`}>
														Manage
													</a>
												</div>
												{#if bundle.specs.length === 0}
													<p class="text-xs text-surface-600-400">None.</p>
												{:else}
													{#each bundle.specs as sp (sp.id)}
														<div class="flex items-center gap-2 rounded-md border border-surface-200-800 px-2 py-1.5">
															<FileCode2 size={12} class="shrink-0 text-surface-600-400" />
															<code class="min-w-0 flex-1 truncate text-xs">{sp.api}</code>
															<Badge tone="neutral">{sp.operationCount} ops</Badge>
														</div>
													{/each}
												{/if}
											</div>
											<div class="space-y-1">
												<div class="flex items-center justify-between text-[11px] uppercase tracking-wide text-surface-600-400">
													<span>Skills</span>
													<a class="normal-case tracking-normal underline hover:text-primary-700-300" href={`/admin/skills?integration=${row.id}`}>
														Manage
													</a>
												</div>
												{#if bundle.skills.length === 0}
													<p class="text-xs text-surface-600-400">None.</p>
												{:else}
													{#each bundle.skills as sk (sk.id)}
														<div class="flex items-center gap-2 rounded-md border border-surface-200-800 px-2 py-1.5">
															<BookOpen size={12} class="shrink-0 text-surface-600-400" />
															<span class="min-w-0 flex-1 truncate text-xs">{sk.name}</span>
															<Badge tone="neutral">priority {sk.priority}</Badge>
														</div>
													{/each}
												{/if}
											</div>
										</div>
									{/if}
								{/if}
							</section>

							<!-- Action catalog -->
							<section>
								<h3 class="mb-2 inline-flex items-center gap-1.5 text-xs font-semibold uppercase tracking-wide text-surface-600-400">
									<Plug size={12} /> Actions
								</h3>
								{#if actionsLoading[row.id] && !actionsMap[row.id]}
									<div class="flex justify-center py-4"><Spinner size="sm" /></div>
								{:else if !actionsMap[row.id] || actionsMap[row.id].length === 0}
									<p class="text-sm text-surface-600-400">
										No actions catalogued. <em>Load spec</em> above, or link one in API specs and press
										<em>Sync actions</em>.
									</p>
								{:else}
									<div class="max-h-[26rem] overflow-y-auto rounded-lg border border-surface-200-800">
										<table class="w-full text-sm">
											<thead class="sticky top-0 bg-surface-100-900 text-left text-xs text-surface-600-400">
												<tr>
													<th class="px-3 py-2 font-medium">Method</th>
													<th class="px-3 py-2 font-medium">Path</th>
													<th class="px-3 py-2 font-medium">Name</th>
													<th class="px-3 py-2 font-medium">Category</th>
													<th class="px-3 py-2"></th>
												</tr>
											</thead>
											<tbody>
												{#each actionsMap[row.id] as a (a.id)}
													<tr class="border-t border-surface-200-800">
														<td class="px-3 py-1.5"><Badge tone={a.readOnly ? 'neutral' : 'warning'}>{a.method}</Badge></td>
														<td class="px-3 py-1.5"><code class="text-xs text-surface-700-300">{a.path}</code></td>
														<td class="px-3 py-1.5">{a.name}</td>
														<td class="px-3 py-1.5 text-xs text-surface-600-400">{a.category || '—'}</td>
														<td class="px-3 py-1.5 text-right">
															<div class="inline-flex items-center gap-1">
																{#if a.readOnly}<Badge tone="neutral">read-only</Badge>{/if}
																{#if !a.enabled}<Badge tone="warning">disabled</Badge>{/if}
																{#if !a.isActive}<Badge tone="error">retired</Badge>{/if}
																<IconButton label={`Edit ${a.name}`} onclick={() => openActionEdit(row.id, a)}>
																	<Pencil size={14} />
																</IconButton>
																<IconButton
																	label={a.enabled ? `Test ${a.name}` : `${a.name} is disabled — enable it to test it`}
																	disabled={!a.enabled || !a.isActive}
																	onclick={() => openTest(row, a)}
																>
																	<Play size={14} />
																</IconButton>
															</div>
														</td>
													</tr>
												{/each}
											</tbody>
										</table>
									</div>
								{/if}
							</section>
						</div>
					{/if}
				</div>
			{/each}
		</div>
	{/if}
</RoleGate>

<Modal bind:open={modalOpen} title="New integration" size="lg">
	<div class="space-y-3">
		<Tabs
			bind:value={modalTab}
			tabs={[
				{ value: 'integration', label: 'Integration' },
				{
					value: 'specs',
					label: stagedSpecs.length ? `API specs (${stagedSpecs.length})` : 'API specs'
				},
				{
					value: 'skills',
					label: stagedSkills.length ? `Skills (${stagedSkills.length})` : 'Skills'
				}
			]}
		/>

		{#if formError}<Alert tone="error">{formError}</Alert>{/if}

		{#if modalTab === 'integration'}
			{@render fields(createForm, false)}
		{:else if modalTab === 'specs'}
			<Alert tone="neutral">
				OpenAPI documents scoped to this integration. Their operations inherit its base URL and
				credentials — which is why there is no auth to fill in here — and become the action
				catalog as soon as the integration is created. Nothing is uploaded until then: if any
				file is rejected, no integration is left behind.
			</Alert>

			<input
				bind:this={newSpecInput}
				type="file"
				accept=".yaml,.yml,.json,text/yaml,application/json"
				multiple
				class="hidden"
				onchange={onNewSpecFiles}
			/>
			<Button variant="secondary" onclick={() => newSpecInput?.click()}>
				<Upload size={15} />Choose .yaml files
			</Button>

			{#if stagedSpecs.length === 0}
				<div
					class="rounded-lg border border-dashed border-surface-200-800 px-4 py-8 text-center text-xs text-surface-600-400"
				>
					No spec staged. You can add one later from the integration's own row — an integration
					with none is a base URL the agent cannot call yet.
				</div>
			{:else}
				<div class="space-y-2">
					{#each stagedSpecs as sp, i (i)}
						<div class="space-y-2 rounded-lg border border-surface-100-900 p-3">
							<div class="flex items-end gap-2">
								<div class="flex-1">
									<Input
										label="api name"
										bind:value={sp.api}
										hint="What the agent passes to discover_operations."
									/>
								</div>
								<IconButton label={`Remove ${sp.api}`} onclick={() => removeStagedSpec(i)}>
									<Trash2 size={14} />
								</IconButton>
							</div>
							<CodeEditor label="Content" language="yaml" bind:value={sp.content} rows={6} />
						</div>
					{/each}
				</div>
			{/if}
		{:else}
			<Alert tone="neutral">
				Prompt skills scoped to this integration — how this particular system behaves, in the
				agent's own words. They join its system prompt once the integration exists, after the
				global skills.
			</Alert>

			<input
				bind:this={newSkillInput}
				type="file"
				accept=".md,.markdown,text/markdown"
				multiple
				class="hidden"
				onchange={onNewSkillFiles}
			/>
			<Button variant="secondary" onclick={() => newSkillInput?.click()}>
				<Upload size={15} />Choose .md files
			</Button>

			{#if stagedSkills.length === 0}
				<div
					class="rounded-lg border border-dashed border-surface-200-800 px-4 py-8 text-center text-xs text-surface-600-400"
				>
					No skill staged. Optional — the agent can call the integration without one.
				</div>
			{:else}
				<div class="space-y-2">
					{#each stagedSkills as sk, i (i)}
						<div class="space-y-2 rounded-lg border border-surface-100-900 p-3">
							<div class="flex items-end gap-2">
								<div class="flex-1">
									<Input label="Name" bind:value={sk.name} hint="Unique across all skills." />
								</div>
								<div class="w-32">
									<Input label="Priority" type="number" bind:value={sk.priority} hint="Lower loads earlier." />
								</div>
								<IconButton label={`Remove ${sk.name}`} onclick={() => removeStagedSkill(i)}>
									<Trash2 size={14} />
								</IconButton>
							</div>
							<CodeEditor label="Content" language="markdown" bind:value={sk.content} rows={6} />
						</div>
					{/each}
				</div>
			{/if}
		{/if}
	</div>

	{#snippet footer()}
		<Button variant="ghost" onclick={() => (modalOpen = false)}>Cancel</Button>
		<Button variant="primary" loading={saving} onclick={create}>
			{stagedSpecs.length || stagedSkills.length
				? `Create with ${stagedSpecs.length + stagedSkills.length} file(s)`
				: 'Create'}
		</Button>
	{/snippet}
</Modal>

<Modal
	bind:open={attachOpen}
	title={`${attachFor?.name ?? ''} — ${attachKind === 'spec' ? 'load API spec' : 'load prompt skill'}`}
	size="lg"
>
	<div class="space-y-3">
		<Alert tone="neutral">
			{#if attachKind === 'spec'}
				A spec attached here belongs to <strong>{attachFor?.name}</strong> and inherits its base URL
				and credentials — which is why there is no auth to fill in. Uploading it also rebuilds the
				action catalog in the same step, so the agent and the workflow builder cannot end up
				describing this system differently.
			{:else}
				A skill attached here belongs to <strong>{attachFor?.name}</strong> and tells the agent how
				this particular system behaves. It is merged into the system prompt after the global
				skills and takes effect on the next turn.
			{/if}
		</Alert>

		{#if attachKind === 'spec'}
			<input
				bind:this={specInput}
				type="file"
				accept=".yaml,.yml,.json,text/yaml,application/json"
				class="hidden"
				onchange={onSpecPick}
			/>
			<div class="flex items-end gap-2">
				<div class="flex-1">
					<Input
						label="api name"
						bind:value={specApi}
						hint="What the agent passes to discover_operations, e.g. netbox. Re-using a name replaces that spec."
					/>
				</div>
				<Button variant="secondary" onclick={() => specInput?.click()}>
					<Upload size={15} />Load file
				</Button>
			</div>
			<CodeEditor
				label="OpenAPI document"
				language="yaml"
				bind:value={specContent}
				rows={12}
				hint="YAML or JSON. Parsed before it saves — an unparseable spec is refused rather than stored with an empty action list."
			/>
		{:else}
			<input
				bind:this={skillInput}
				type="file"
				accept=".md,.markdown,text/markdown"
				class="hidden"
				onchange={onSkillPick}
			/>
			<div class="flex items-end gap-2">
				<div class="flex-1">
					<Input label="Skill name" bind:value={skillName} hint="Unique. Re-using a name replaces that skill." />
				</div>
				<Button variant="secondary" onclick={() => skillInput?.click()}>
					<Upload size={15} />Load .md
				</Button>
			</div>
			<CodeEditor
				label="Skill markdown"
				language="markdown"
				bind:value={skillContent}
				rows={12}
				hint="Merged into the agent's system prompt after the global skills. It takes effect on the next turn."
			/>
		{/if}

		<!-- Feedback sits next to the button that produced it, so a rejected upload
		     does not look like nothing happening. -->
		{#if attachError}
			<Alert tone="error">
				{attachError}
				{#if adoptable === 'spec'}
					<div class="mt-2 space-y-1.5">
						<p class="text-xs">
							Taking it over replaces its stored document with the one above, and repoints it at
							{attachFor?.name}'s base URL and credentials. Its own are discarded.
						</p>
						<Button variant="secondary" loading={attaching} onclick={() => attachSpec(true)}>
							Replace it and attach to {attachFor?.name}
						</Button>
					</div>
				{:else if adoptable === 'skill'}
					<div class="mt-2 space-y-1.5">
						<p class="text-xs">
							Taking it over replaces its stored content with the text above, and scopes it to
							{attachFor?.name} so it stops applying to other conversations.
							<a class="underline" href="/admin/skills" target="_blank" rel="noreferrer">
								Read the current one first
							</a> if you did not write it.
						</p>
						<Button variant="secondary" loading={attaching} onclick={() => attachSkill(true)}>
							Replace it and attach to {attachFor?.name}
						</Button>
					</div>
				{/if}
			</Alert>
		{/if}
	</div>

	{#snippet footer()}
		<Button variant="ghost" onclick={() => (attachOpen = false)}>Cancel</Button>
		<Button
			variant="primary"
			loading={attaching}
			onclick={() => (attachKind === 'spec' ? attachSpec() : attachSkill())}
		>
			{attachKind === 'spec' ? 'Attach spec' : 'Attach skill'}
		</Button>
	{/snippet}
</Modal>

<Modal bind:open={actionEditOpen} title={`Edit action — ${actionEditFor?.action.name ?? ''}`} size="md">
	{#if actionEditFor}
		{@const a = actionEditFor.action}
		<div class="space-y-3">
			<div class="flex items-center gap-2 rounded-lg border border-surface-200-800 px-3 py-2">
				<Badge tone={a.readOnly ? 'neutral' : 'warning'}>{a.method}</Badge>
				<code class="min-w-0 flex-1 truncate text-xs">{a.path}</code>
			</div>
			<p class="text-xs text-surface-600-400">
				Method and path come from the spec — change them there and sync, or the next sync
				would put them back.
			</p>
			<Input label="Name" bind:value={actionForm.name} required />
			<Textarea label="Description" bind:value={actionForm.description} rows={3} />
			<Input label="Category" bind:value={actionForm.category} hint="Groups the action in pickers." />
			<div class="flex flex-wrap gap-4 pt-1">
				<Checkbox bind:checked={actionForm.enabled} label="Enabled" />
				<Checkbox bind:checked={actionForm.readOnly} label="Read-only" />
			</div>
			<p class="text-xs text-surface-600-400">
				A disabled action is refused by workflows and the agent. Read-only marks a call that
				changes nothing, so a run records it as unchanged.
			</p>
			{#if actionError}<Alert tone="error">{actionError}</Alert>{/if}
		</div>
	{/if}
	{#snippet footer()}
		<Button variant="ghost" onclick={() => (actionEditOpen = false)}>Cancel</Button>
		<Button variant="primary" loading={actionSaving} onclick={saveActionEdit}>Save action</Button>
	{/snippet}
</Modal>

<Modal
	bind:open={testOpen}
	title={testFor ? `Test — ${testFor.action.method} ${testFor.action.path}` : 'Test action'}
	size="lg"
>
	{#if testFor}
		<div class="space-y-3">
			<p class="text-xs text-surface-600-400">
				Calls <strong>{testFor.integration.name}</strong> once, through the same path a workflow
				step takes — its base URL, credentials, TLS and network policy. Nothing is stored but an
				audit entry naming the call.
			</p>
			{#if testMutates}
				<Alert tone="warning">
					This is a real {testFor.action.method} — whatever it creates, changes or deletes on
					{testFor.integration.name} happens.
				</Alert>
			{/if}

			<div class="grid gap-3 md:grid-cols-2">
				<CodeEditor
					label="Path params"
					language="json"
					bind:value={testParams}
					rows={5}
					hint={'JSON object, one key per {placeholder} in the path.'}
				/>
				<CodeEditor
					label="Query"
					language="json"
					bind:value={testQuery}
					rows={5}
					hint={'JSON object, e.g. {"limit": 5}. Optional.'}
				/>
			</div>
			<CodeEditor
				label="Body"
				language="json"
				bind:value={testBody}
				rows={6}
				hint="JSON sent as the request body. Optional; usually empty for a GET."
			/>

			{#if testError}<Alert tone="error">{testError}</Alert>{/if}

			{#if testRunning}
				<div class="flex justify-center py-6"><Spinner /></div>
			{:else if testResult}
				<div class="space-y-2 rounded-lg border border-surface-200-800 p-3">
					<div class="flex flex-wrap items-center gap-2 text-xs text-surface-600-400">
						{#if testResult.output?.status_code !== undefined}
							<Badge tone={testResult.success ? 'success' : 'error'}>HTTP {testResult.output.status_code}</Badge>
						{:else}
							<Badge tone={testResult.success ? 'success' : 'error'}>
								{testResult.success ? 'ok' : (testResult.errorCode ?? 'failed')}
							</Badge>
						{/if}
						<span>{testResult.elapsedMs} ms</span>
					</div>
					{#if testResult.error}
						<p class="text-sm text-error-600-400">{testResult.error}</p>
					{/if}
					{#if testResult.output?.body !== undefined}
						<div>
							<div class="mb-1 text-xs font-medium text-surface-600-400">Response body</div>
							<pre class="max-h-72 overflow-auto whitespace-pre-wrap rounded-md bg-surface-100-900 p-2 text-xs">{pretty(testResult.output.body)}</pre>
						</div>
					{/if}
					{#if testResult.output?.headers}
						<details>
							<summary class="cursor-pointer text-xs text-surface-600-400">Response headers</summary>
							<pre class="mt-1 max-h-48 overflow-auto rounded-md bg-surface-100-900 p-2 text-xs">{pretty(testResult.output.headers)}</pre>
						</details>
					{/if}
				</div>
			{/if}
		</div>
	{/if}
	{#snippet footer()}
		<Button variant="ghost" onclick={() => (testOpen = false)}>Close</Button>
		<Button variant={testMutates ? 'danger' : 'primary'} loading={testRunning} onclick={runTest}>
			{#if !testRunning}<Play size={14} />{/if}{testMutates ? `Send ${testFor?.action.method}` : 'Run test'}
		</Button>
	{/snippet}
</Modal>
