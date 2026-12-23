(() => {
    const workspace = document.querySelector('[data-orchestration-designer]');
    if (!workspace || workspace.dataset.designerInitialized === 'true') return;
    workspace.dataset.designerInitialized = 'true';

    const orchestrationId = workspace.dataset.orchestrationId || '';
    const versionId = workspace.dataset.versionId || '';
    const canEdit = workspace.dataset.canEdit === 'true';
    const token = document.querySelector('[data-designer-token] input[name="__RequestVerificationToken"]')?.value || '';
    const settingsDrawer = document.querySelector('[data-version-settings-drawer]');
    const settingsBackdrop = document.querySelector('[data-version-settings-backdrop]');
    const editorDrawer = document.querySelector('[data-element-editor-drawer]');
    const editorBackdrop = document.querySelector('[data-element-editor-backdrop]');
    const editorBody = editorDrawer?.querySelector('[data-element-editor-body]');
    const editorTitle = editorDrawer?.querySelector('[data-element-editor-title]');
    const editorKind = editorDrawer?.querySelector('[data-element-editor-kind]');
    const editorActions = editorDrawer?.querySelector('[data-element-editor-actions]');
    const editorStatus = editorDrawer?.querySelector('[data-element-editor-status]');

    const value = (object, name, fallback = '') => {
        if (!object) return fallback;
        if (Object.prototype.hasOwnProperty.call(object, name)) return object[name];
        const camel = name.charAt(0).toLowerCase() + name.slice(1);
        return Object.prototype.hasOwnProperty.call(object, camel) ? object[camel] : fallback;
    };
    const nodeData = node => value(node, 'Data', {});
    const nodeKind = node => {
        const raw = value(node, 'Kind', '');
        if (typeof raw === 'number') return ['trigger', 'stage', 'task', 'condition', 'transformation', 'validation', 'parallelsplit', 'paralleljoin'][raw] || '';
        const element = value(node, 'Data', {})?.Element;
        return String(element || raw).replace(/\s+/g, '').toLowerCase();
    };
    const nodeId = node => String(value(node, 'Id', ''));
    const rawId = (id, prefix) => String(id || '').startsWith(prefix) ? String(id).slice(prefix.length) : String(id || '');
    const handlerUrl = (url, handler) => {
        const result = new URL(url, window.location.origin);
        result.searchParams.set('handler', handler);
        return result.toString();
    };
    const notify = (message, tone = 'neutral') => {
        let toast = document.querySelector('[data-roadmap-toast]');
        if (!toast) {
            toast = document.createElement('div');
            toast.className = 'od-roadmap-toast';
            toast.dataset.roadmapToast = '';
            toast.setAttribute('role', 'status');
            document.body.append(toast);
        }
        toast.textContent = message;
        toast.dataset.tone = tone;
        toast.hidden = false;
        window.clearTimeout(toast._timer);
        toast._timer = window.setTimeout(() => { toast.hidden = true; }, 3200);
    };
    const confirmAction = async (title, message, confirmText = 'Delete') => {
        if (window.OrchestratorMessages?.confirm) {
            return window.OrchestratorMessages.confirm({
                title,
                message,
                confirmText,
                cancelText: 'Cancel',
                type: 'danger'
            });
        }
        notify('Confirmation UI is unavailable. Reload the page and try again.', 'danger');
        return false;
    };
    const responseError = async response => {
        const fallback = `The change could not be saved (${response.status}).`;
        const contentType = response.headers.get('content-type') || '';
        if (contentType.includes('application/json')) {
            const payload = await response.json().catch(() => null);
            return value(payload, 'message', value(payload, 'title', fallback));
        }
        const text = (await response.text()).trim();
        if (!text || /<\/?(?:html|body|head)(?:\s|>)/i.test(text)) return fallback;
        return text.length > 240 ? `${text.slice(0, 237)}...` : text;
    };
    const postJson = async (url, body) => {
        const response = await fetch(url, {
            method: 'POST',
            headers: {
                'Content-Type': 'application/json',
                ...(token ? { RequestVerificationToken: token } : {})
            },
            body: JSON.stringify(body)
        });
        if (!response.ok) throw new Error(await responseError(response));
        return response;
    };
    const postForm = async (url, fields, json = false) => {
        const body = new FormData();
        if (token) body.set('__RequestVerificationToken', token);
        Object.entries(fields).forEach(([name, fieldValue]) => body.set(name, fieldValue ?? ''));
        const response = await fetch(url, {
            method: 'POST',
            headers: {
                ...(token ? { RequestVerificationToken: token } : {}),
                ...(json ? { Accept: 'application/json', 'X-Requested-With': 'XMLHttpRequest' } : {})
            },
            body
        });
        if (!response.ok) throw new Error(await responseError(response));
        return response;
    };
    const readClipboard = async () => {
        try {
            if (navigator.clipboard?.readText) return await navigator.clipboard.readText();
        } catch { /* Import remains available when clipboard permission is denied. */ }
        throw new Error('Clipboard access is unavailable. Use Import JSON instead.');
    };
    const writeClipboard = async (text, label) => {
        try {
            if (!navigator.clipboard?.writeText) throw new Error('Clipboard unavailable');
            await navigator.clipboard.writeText(text);
            notify(`${label} copied.`, 'success');
        } catch {
            const blobUrl = URL.createObjectURL(new Blob([text], { type: 'application/json' }));
            const download = document.createElement('a');
            download.href = blobUrl;
            download.download = `${label.toLowerCase().replace(/\s+/g, '-')}.roadmap.json`;
            download.click();
            URL.revokeObjectURL(blobUrl);
            notify('Clipboard access is unavailable; a JSON package was downloaded instead.', 'warning');
        }
    };
    const exportPackage = (text, label) => {
        const blobUrl = URL.createObjectURL(new Blob([text], { type: 'application/json' }));
        const download = document.createElement('a');
        download.href = blobUrl;
        download.download = `${label.toLowerCase().replace(/\s+/g, '-')}.roadmap.json`;
        download.click();
        URL.revokeObjectURL(blobUrl);
    };
    const roadmapElementUrl = (elementType, stageId = '') => ['task', 'parallelGroup'].includes(elementType)
        ? workspace.dataset.stagePageTemplate.replace('__stageId__', encodeURIComponent(stageId))
        : window.location.href;
    const loadRoadmapPackage = async (elementType, elementId, stageId = '') => {
        const url = new URL(handlerUrl(roadmapElementUrl(elementType, stageId), 'RoadmapElement'));
        url.searchParams.set('elementType', elementType);
        url.searchParams.set('elementId', elementId);
        url.searchParams.set('versionId', versionId);
        const response = await fetch(url, { credentials: 'same-origin', cache: 'no-store' });
        const body = await response.json().catch(() => ({}));
        if (!response.ok) throw new Error(body.message || 'The roadmap element could not be copied.');
        return body.package;
    };
    const pasteRoadmapPackage = async (packageText, elementType = '', stageId = '', placement = null) => {
        if (!packageText) return;
        let parsed;
        try { parsed = JSON.parse(packageText); }
        catch { throw new Error('The clipboard does not contain a roadmap element.'); }
        if (parsed.kind !== 'krackend-roadmap-element' || parsed.schemaVersion !== 1)
            throw new Error('The clipboard does not contain a compatible roadmap element.');
        elementType ||= parsed.elementType;
        if (parsed.elementType !== elementType)
            throw new Error(`This insertion point does not accept a ${parsed.elementType}.`);
        const previewName = parsed.data?.name || parsed.data?.key || parsed.data?.Name || parsed.data?.Key || `copied ${elementType}`;
        const accepted = await confirmAction(`Paste ${elementType}`, `Create “${previewName}” in this roadmap?`, 'Paste');
        if (!accepted) return;
        const response = await postJson(handlerUrl(roadmapElementUrl(elementType, stageId), 'PasteRoadmapElement'), {
            package: packageText,
            elementType,
            versionId,
            stageId
        });
        const body = await response.json().catch(() => ({}));
        if (placement?.root && body.id) {
            await placePastedRoadmapElement(placement.root, placement, elementType, body.id);
        }
        notify(`${elementType[0].toUpperCase()}${elementType.slice(1)} created.`, 'success');
        await refreshRoadmap('forward');
    };
    const importRoadmapPackage = (elementType = '', stageId = '', placement = null) => new Promise((resolve, reject) => {
        const picker = document.createElement('input');
        picker.type = 'file';
        picker.accept = 'application/json,.json';
        picker.hidden = true;
        picker.addEventListener('change', async () => {
            try {
                const file = picker.files?.[0];
                if (!file) return resolve();
                if (file.size > 2_000_000) throw new Error('The roadmap package is larger than 2 MB.');
                await pasteRoadmapPackage(await file.text(), elementType, stageId, placement);
                resolve();
            } catch (error) { reject(error); }
            finally { picker.remove(); }
        }, { once: true });
        document.body.append(picker);
        picker.click();
    });
    let roadmapRefresh = Promise.resolve();
    const refreshRoadmap = (view = 'forward', focusNodeId = '') => {
        roadmapRefresh = roadmapRefresh.then(async () => {
            const currentSet = workspace.querySelector('[data-roadmap-set]');
            if (!currentSet) return;
            const currentUrl = new URL(window.location.href);
            if (view === 'compensation') currentUrl.searchParams.set('designView', 'compensation');
            else currentUrl.searchParams.delete('designView');
            currentUrl.searchParams.set('_roadmap', String(Date.now()));
            const response = await fetch(currentUrl, { cache: 'no-store', headers: { 'X-Roadmap-Refresh': 'true' } });
            if (!response.ok) throw new Error('The roadmap could not be refreshed.');
            const documentCopy = new DOMParser().parseFromString(await response.text(), 'text/html');
            const replacement = documentCopy.querySelector('[data-orchestration-designer] [data-roadmap-set]');
            if (!replacement) throw new Error('The refreshed roadmap was not returned.');
            ['forward', 'compensation'].forEach(roadmapView => {
                const currentRoot = currentSet.querySelector(`[data-roadmap-view-panel="${roadmapView}"] [data-orchestration-roadmap]`);
                const nextRoot = replacement.querySelector(`[data-roadmap-view-panel="${roadmapView}"] [data-orchestration-roadmap]`);
                currentRoot?.roadmapController?.refreshFrom(nextRoot);
            });
            const relationsPayload = replacement.querySelector('[data-roadmap-relations]');
            currentSet.roadmapRelations = relationsPayload ? JSON.parse(relationsPayload.textContent || '[]') : [];
            const panel = currentSet.querySelector(`[data-roadmap-view-panel="${view}"]`);
            if (panel?.hidden) currentSet.querySelector(`[data-roadmap-show-view="${view}"]`)?.click();
            const controller = panel?.querySelector('[data-orchestration-roadmap]')?.roadmapController;
            if (focusNodeId) window.setTimeout(() => controller?.openNode(focusNodeId), 0);
            currentUrl.searchParams.delete('_roadmap');
            window.history.replaceState(window.history.state, '', currentUrl);
        }).catch(error => notify(error.message || 'The roadmap could not be refreshed.', 'danger'));
        return roadmapRefresh;
    };
    const showViewAfterReload = view => refreshRoadmap(view);
    const currentView = root => root.closest('[data-roadmap-view-panel]')?.dataset.roadmapViewPanel || 'forward';

    const undoStack = [];
    const redoStack = [];
    let replayingHistory = false;
    const syncHistoryButtons = () => {
        document.querySelectorAll('[data-roadmap-undo]').forEach(button => {
            button.disabled = replayingHistory || undoStack.length === 0;
            button.title = undoStack.length ? `Undo ${undoStack.at(-1).label}` : 'Nothing to undo';
        });
        document.querySelectorAll('[data-roadmap-redo]').forEach(button => {
            button.disabled = replayingHistory || redoStack.length === 0;
            button.title = redoStack.length ? `Redo ${redoStack.at(-1).label}` : 'Nothing to redo';
        });
    };
    const remember = command => {
        if (replayingHistory || !command?.undo || !command?.redo) return;
        undoStack.push(command);
        if (undoStack.length > 30) undoStack.shift();
        redoStack.length = 0;
        syncHistoryButtons();
    };
    const runHistory = async direction => {
        const source = direction === 'undo' ? undoStack : redoStack;
        const target = direction === 'undo' ? redoStack : undoStack;
        const command = source.pop();
        if (!command || replayingHistory) return;
        replayingHistory = true;
        syncHistoryButtons();
        try {
            await command[direction]();
            target.push(command);
            notify(`${direction === 'undo' ? 'Undid' : 'Redid'} ${command.label}.`, 'success');
        } catch (error) {
            source.push(command);
            notify(error.message || `The change could not be ${direction === 'undo' ? 'undone' : 'redone'}.`, 'danger');
        } finally {
            replayingHistory = false;
            syncHistoryButtons();
        }
    };

    const openSettings = () => {
        if (!settingsDrawer) return;
        settingsDrawer.hidden = false;
        if (settingsBackdrop) settingsBackdrop.hidden = false;
        settingsDrawer.querySelector('input:not([type="hidden"]), button')?.focus({ preventScroll: true });
    };
    const closeSettings = () => {
        if (settingsDrawer) settingsDrawer.hidden = true;
        if (settingsBackdrop) settingsBackdrop.hidden = true;
    };
    document.querySelector('[data-open-version-settings]')?.addEventListener('click', openSettings);
    document.querySelectorAll('[data-close-version-settings]').forEach(button => button.addEventListener('click', closeSettings));
    settingsBackdrop?.addEventListener('click', closeSettings);

    const openEditor = (kind, title, content) => {
        if (!editorDrawer || !editorBody) return;
        editorKind.textContent = kind;
        editorTitle.textContent = title || 'Configuration';
        editorActions?.replaceChildren();
        if (editorStatus) editorStatus.textContent = '';
        editorBody.replaceChildren(content);
        const footer = editorBody.querySelector('.od-element-editor-footer');
        const save = footer?.querySelector('.z-button-primary');
        const status = footer?.querySelector('.od-item-meta');
        if (save && editorActions) {
            const proxy = el('button', 'z-button z-button-primary', save.textContent || 'Save');
            proxy.type = 'button';
            proxy.addEventListener('click', () => save.click());
            editorActions.append(proxy);
            const mirrorStatus = () => {
                proxy.disabled = save.disabled;
                const message = status?.textContent || '';
                if (editorStatus) editorStatus.textContent = message.startsWith('Unsaved changes')
                    ? 'Unsaved'
                    : message.startsWith('Changes are saved') ? 'Ready' : message;
            };
            mirrorStatus();
            new MutationObserver(mirrorStatus).observe(footer, { childList: true, subtree: true, characterData: true, attributes: true });
            footer.hidden = true;
        }
        editorDrawer.hidden = false;
        if (editorBackdrop) editorBackdrop.hidden = false;
        editorBody.querySelector('input:not([type="hidden"]), select, textarea, button')?.focus({ preventScroll: true });
    };
    const closeEditor = () => {
        if (editorDrawer) editorDrawer.hidden = true;
        if (editorBackdrop) editorBackdrop.hidden = true;
        editorBody?.replaceChildren();
        editorActions?.replaceChildren();
        if (editorStatus) editorStatus.textContent = '';
    };
    document.querySelectorAll('[data-close-element-editor]').forEach(button => button.addEventListener('click', closeEditor));
    editorBackdrop?.addEventListener('click', closeEditor);

    const el = (tag, className = '', text = '') => {
        const element = document.createElement(tag);
        if (className) element.className = className;
        if (text) element.textContent = text;
        return element;
    };
    const section = (title, description = '') => {
        const collapsible = ['Gates', 'Resilience', 'Parallel lanes', 'Forward relations'].includes(title);
        const wrapper = el(collapsible ? 'details' : 'section', `od-element-editor-section${collapsible ? ' is-collapsible' : ''}`);
        const header = el(collapsible ? 'summary' : 'header');
        const copy = el('div');
        copy.append(el('h3', '', title));
        if (description) copy.append(el('p', '', description));
        if (collapsible) header.append(el('i', 'bi bi-chevron-right od-element-editor-section-chevron'));
        header.append(copy);
        wrapper.append(header);
        return wrapper;
    };
    const field = (label, input, wide = false, help = '') => {
        const wrapper = el('label', `od-element-editor-field${wide ? ' is-wide' : ''}${input?.type === 'checkbox' ? ' is-checkbox' : ''}`);
        wrapper.append(document.createTextNode(label), input);
        if (help) wrapper.append(el('small', 'od-item-meta', help));
        return wrapper;
    };
    const toggleField = (label, description, control, wide = false) => {
        const wrapper = el('label', `od-element-editor-toggle${wide ? ' is-wide' : ''}`);
        const copy = el('span', 'od-element-editor-toggle-copy');
        copy.append(el('strong', '', label));
        if (description) copy.append(el('small', '', description));
        const switcher = el('span', 'od-element-editor-toggle-control');
        const track = el('span', 'od-element-editor-toggle-track');
        track.append(el('span'));
        control.setAttribute('role', 'switch');
        switcher.append(control, track);
        wrapper.append(copy, switcher);
        return wrapper;
    };
    const input = (type = 'text') => {
        const element = document.createElement('input');
        element.type = type;
        return element;
    };
    const select = options => {
        const element = document.createElement('select');
        options.forEach(optionValue => {
            const option = document.createElement('option');
            option.value = optionValue;
            option.textContent = optionValue;
            element.append(option);
        });
        return element;
    };
    const bind = (control, hidden) => {
        const read = () => hidden.value = control.type === 'checkbox' ? String(control.checked) : control.value;
        if (control.type === 'checkbox') control.checked = hidden.value === 'true';
        else control.value = hidden.value || '';
        control.addEventListener('input', read);
        control.addEventListener('change', read);
        return control;
    };
    const chipEditor = (initialValue, onChange = null) => {
        const host = el('div', 'od-chip-editor');
        const list = el('div', 'od-chip-list');
        const entry = input(); entry.className = 'od-chip-input'; entry.placeholder = 'Error code + Enter';
        let values = new Set(String(initialValue || '').split(',').map(item => item.trim()).filter(Boolean));
        const commit = () => onChange?.([...values].join(','));
        const render = () => {
            list.replaceChildren();
            values.forEach(code => {
                const chip = el('span', 'od-input-chip');
                chip.append(el('span', '', code));
                const remove = el('button', 'od-chip-remove', '×'); remove.type = 'button'; remove.setAttribute('aria-label', `Remove ${code}`);
                remove.addEventListener('click', () => { values.delete(code); render(); commit(); });
                chip.append(remove); list.append(chip);
            });
        };
        const add = () => {
            const additions = entry.value.split(',').map(item => item.trim()).filter(Boolean);
            if (!additions.length) return;
            additions.forEach(code => values.add(code));
            entry.value = ''; render(); commit();
        };
        entry.addEventListener('keydown', event => {
            if (event.key !== 'Enter' && event.key !== ',') return;
            event.preventDefault(); add();
        });
        entry.addEventListener('blur', add);
        host.append(list, entry); render(); commit();
        return { element: host, value: () => [...values].join(',') };
    };
    const policyEditor = (title, description, icon, initialValue, controls, onChange = null) => {
        const wrapper = el('section', 'od-task-policy-editor');
        const heading = el('div', 'od-task-policy-heading');
        const identity = el('div', 'od-task-policy-identity');
        const glyph = el('i', `bi ${icon}`);
        const copy = el('div');
        copy.append(el('h3', '', title), el('p', '', description));
        identity.append(glyph, copy);
        const enabled = input('checkbox');
        enabled.checked = Boolean(initialValue);
        heading.append(identity, toggleField(`Enable ${title.toLowerCase()}`, `Apply this policy to the task.`, enabled));
        const fields = el('div', 'od-element-editor-grid od-task-policy-fields');
        controls.forEach(control => fields.append(control));
        const state = { value: enabled.checked };
        const listeners = [];
        const refresh = () => {
            state.value = enabled.checked;
            wrapper.classList.toggle('is-enabled', state.value);
            fields.hidden = !state.value;
            fields.querySelectorAll('input, select, textarea, button').forEach(control => { control.disabled = !state.value; });
            onChange?.(state.value);
            listeners.forEach(listener => listener(state.value));
        };
        enabled.addEventListener('change', refresh);
        wrapper.append(heading, fields);
        refresh();
        return { element: wrapper, state, onStateChanged: listener => listeners.push(listener) };
    };
    const warnZeroRetries = (policy, retries) => {
        const warning = el('p', 'alert alert-warning', 'Retry is enabled with 0 retries. Only the original attempt will run.');
        warning.setAttribute('role', 'status');
        warning.dataset.retryZeroWarning = '';
        const refresh = () => { warning.hidden = !policy.state.value || Number(retries.value || 0) !== 0; };
        retries.addEventListener('input', refresh);
        retries.addEventListener('change', refresh);
        policy.onStateChanged(refresh);
        policy.element.append(warning);
        refresh();
    };
    const taskWizard = steps => {
        const wizard = el('div', 'od-task-wizard');
        const navigation = el('nav', 'od-task-wizard-steps');
        navigation.setAttribute('aria-label', 'Task editor steps');
        navigation.setAttribute('role', 'tablist');
        const panels = el('div', 'od-task-wizard-panels');
        const buttons = [];
        const statuses = [];
        const prefix = `task_wizard_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 7)}`;
        let activeStep = 0;

        steps.forEach((step, index) => {
            const button = el('button', 'od-task-wizard-step');
            button.type = 'button';
            button.setAttribute('role', 'tab');
            button.setAttribute('aria-controls', `${prefix}_panel_${index}`);
            const marker = el('span', 'od-task-wizard-step-number', String(index + 1));
            const label = el('span', 'od-task-wizard-step-copy');
            label.append(el('strong', '', step.title));
            const status = el('small');
            label.append(status);
            button.append(marker, label);
            navigation.append(button);
            buttons.push(button);
            statuses.push(status);

            step.element.classList.add('od-task-wizard-panel');
            step.element.id = `${prefix}_panel_${index}`;
            step.element.setAttribute('role', 'tabpanel');
            panels.append(step.element);
            button.addEventListener('click', () => showStep(index));
            step.onStatusChanged?.(() => render());
        });

        const controls = el('div', 'od-task-wizard-controls');
        const progress = el('span', 'od-item-meta');
        const actions = el('div');
        const back = el('button', 'z-button z-button-ghost', 'Back'); back.type = 'button';
        const next = el('button', 'z-button z-button-secondary'); next.type = 'button';
        back.addEventListener('click', () => showStep(activeStep - 1));
        next.addEventListener('click', () => showStep(activeStep + 1));
        actions.append(back, next);
        controls.append(progress, actions);

        const render = () => {
            steps.forEach((step, index) => {
                const active = index === activeStep;
                buttons[index].classList.toggle('is-active', active);
                buttons[index].setAttribute('aria-selected', String(active));
                buttons[index].tabIndex = active ? 0 : -1;
                step.element.hidden = !active;
                statuses[index].textContent = step.status?.() || (index === 0 ? 'Task configuration' : 'Optional');
            });
            progress.textContent = `Step ${activeStep + 1} of ${steps.length}`;
            back.hidden = activeStep === 0;
            next.hidden = activeStep === steps.length - 1;
            if (!next.hidden) next.textContent = `Next: ${steps[activeStep + 1].title}`;
        };
        const showStep = index => {
            if (index < 0 || index >= steps.length) return;
            activeStep = index;
            render();
            editorBody?.scrollTo({ top: 0, behavior: 'smooth' });
            window.setTimeout(() => steps[index].element.querySelector('input:not([type="hidden"]):not(:disabled), select:not(:disabled), textarea:not(:disabled), button:not(:disabled)')?.focus({ preventScroll: true }), 0);
        };

        wizard.append(navigation, panels, controls);
        render();
        return wizard;
    };
    const openButterMorph = (contextKey, designerKind, title) => {
        if (!window.ButterMorphHost?.openFrame) {
            notify('The ButterMorph designer could not be loaded.', 'danger');
            return;
        }
        const validation = designerKind === 'validation';
        const route = canEdit
            ? (validation ? '/buttermorph/validations/designer' : '/buttermorph/designer')
            : (validation ? '/buttermorph/validations/viewer' : '/buttermorph/mappings/viewer');
        window.ButterMorphHost.openFrame(`${route}?context=${encodeURIComponent(contextKey)}${canEdit ? '&mode=edit' : ''}`, {
            title,
            width: '96vw',
            height: '92vh'
        });
    };
    window.addEventListener('message', event => {
        if (event.data?.type === 'ButterMorphDesignerSaved' || event.data?.type === 'ButterMorphValidationDesignerSaved')
            refreshRoadmap(activeDesignerView());
    });

    const taskDefaults = {
        TaskId: '', StageId: '', Key: '', Name: '', Kind: 'Messaging', ExecutionMode: 'Sequential', ParallelGroupId: '',
        DispatchType: 'FireAndWaitCallback', OnErrorPolicy: 'Stop', IsEnabled: 'true', Notes: '',
        HasExecutionCondition: 'false', ConditionEngine: 'DSL', ConditionDslExpression: 'true',
        HasTransformation: 'false', TransformationEngine: 'DSL', TransformationDsl: '',
        HttpBaseUrlVariableRef: '', HttpRelativePath: '', HttpMethod: 'POST', HttpExpectedStatusCodes: '200', HttpAllowSyncResponse: 'false',
        HasHttpSchemaValidation: 'false', HttpSchemaContractKey: '', HttpSchemaContractVersion: '1.0.0', HttpSchemaRegistryProviderId: '', HttpSchemaStrictMode: 'false',
        MessagingTopic: '', MessagingRoutingScope: '', MessagingVersion: '1.0.0', HasMessagingSchemaValidation: 'false',
        MessagingSchemaContractKey: '', MessagingSchemaContractVersion: '1.0.0', MessagingSchemaRegistryProviderId: '', MessagingSchemaStrictMode: 'false',
        HasMessagingRequestValidation: 'false', MessagingRequestValidationDsl: '', MessagingRequestValidationErrorCode: 'RequestValidationFailed',
        HasMessagingResponseValidation: 'false', MessagingResponseValidationDsl: '', MessagingResponseValidationErrorCode: 'ResponseValidationFailed',
        PluginId: '',
        HasRetryPolicy: 'false', RetryStrategyType: 'Fixed', RetryMaxRetries: '0', RetryDelaySeconds: '1', RetryableErrorCodes: '', RetryStopOnNonRetryableError: 'false',
        HasTimeoutPolicy: 'false', TimeoutSeconds: '30', TimeoutBehavior: 'Fail', TimeoutFailErrorCode: 'TASK_TIMEOUT', TimeoutWaitSeconds: '15', TimeoutAction: 'Block',
        TimeoutReconcileRetryStrategyType: 'Fixed', TimeoutReconcileRetries: '3', TimeoutReconcileDelaySeconds: '5', TimeoutReconcileRetryableErrorCodes: '', TimeoutReconcileStopOnNonRetryableError: 'false',
        HasCompensation: 'false', CompensationKind: 'Messaging', CompensationDispatchType: 'FireAndForget', CompensationOnErrorPolicy: 'Stop',
        CompensationHttpBaseUrlVariableRef: '', CompensationHttpRelativePath: '', CompensationHttpMethod: 'POST', CompensationHttpExpectedStatusCodes: '200', CompensationHttpAllowSyncResponse: 'false',
        HasCompensationHttpSchemaValidation: 'false', CompensationHttpSchemaContractKey: '', CompensationHttpSchemaContractVersion: '1.0.0', CompensationHttpSchemaRegistryProviderId: '', CompensationHttpSchemaStrictMode: 'false',
        CompensationMessagingTopic: '', CompensationMessagingRoutingScope: '', CompensationMessagingVersion: '1.0.0', HasCompensationMessagingSchemaValidation: 'false',
        CompensationMessagingSchemaContractKey: '', CompensationMessagingSchemaContractVersion: '1.0.0', CompensationMessagingSchemaRegistryProviderId: '', CompensationMessagingSchemaStrictMode: 'false',
        HasCompensationMessagingRequestValidation: 'false', CompensationMessagingRequestValidationDsl: '', CompensationMessagingRequestValidationErrorCode: 'RequestValidationFailed',
        HasCompensationMessagingResponseValidation: 'false', CompensationMessagingResponseValidationDsl: '', CompensationMessagingResponseValidationErrorCode: 'ResponseValidationFailed',
        CompensationPluginId: '',
        HasCompensationExecutionCondition: 'false', CompensationConditionEngine: 'DSL', CompensationConditionDslExpression: 'true',
        HasCompensationTransformation: 'false', CompensationTransformationEngine: 'DSL', CompensationTransformationDsl: '',
        HasCompensationRetryPolicy: 'false', CompensationRetryStrategyType: 'Fixed', CompensationRetryMaxRetries: '0', CompensationRetryDelaySeconds: '1', CompensationRetryableErrorCodes: '', CompensationRetryStopOnNonRetryableError: 'false',
        HasCompensationTimeoutPolicy: 'false', CompensationTimeoutSeconds: '30', CompensationTimeoutBehavior: 'Fail', CompensationTimeoutFailErrorCode: 'TIMEOUT', CompensationTimeoutWaitSeconds: '15', CompensationTimeoutAction: 'Block',
        CompensationTimeoutReconcileRetryStrategyType: 'Fixed', CompensationTimeoutReconcileRetries: '3', CompensationTimeoutReconcileDelaySeconds: '5', CompensationTimeoutReconcileRetryableErrorCodes: '', CompensationTimeoutReconcileStopOnNonRetryableError: 'false'
    };

    const taskGate = (title, icon, stateField, hidden, controls) => {
        const details = el('details', 'od-element-editor-gate');
        const summary = el('summary');
        const titleWrap = el('span', 'od-element-editor-gate-title');
        const glyph = el('i', `bi ${icon}`);
        const titleText = el('span', '', title);
        const state = el('span', 'od-element-editor-gate-state');
        titleWrap.append(glyph, titleText);
        summary.append(titleWrap, state);
        const content = el('div', 'od-element-editor-gate-content');
        controls.forEach(control => content.append(control));
        const actions = el('div', 'od-element-editor-gate-actions');
        const toggle = el('button', 'z-button z-button-ghost');
        toggle.type = 'button';
        const refresh = () => {
            const configured = hidden[stateField].value === 'true';
            state.textContent = configured ? 'Configured' : 'Not configured';
            toggle.textContent = configured ? 'Remove gate' : 'Add gate';
            controls.forEach(control => control.hidden = !configured);
            if (!configured) details.open = false;
        };
        toggle.addEventListener('click', () => {
            const configured = hidden[stateField].value === 'true';
            hidden[stateField].value = String(!configured);
            details.open = !configured;
            refresh();
        });
        actions.append(toggle);
        content.append(actions);
        details.append(summary, content);
        refresh();
        return details;
    };

    const createTaskForm = (payload, stageId, actionUrl, parallelGroups = []) => {
        const form = el('form', 'od-element-editor-form');
        const hidden = {};
        const source = { ...taskDefaults };
        Object.keys(source).forEach(key => {
            const existing = value(payload, key, source[key]);
            source[key] = typeof existing === 'boolean' ? String(existing) : String(existing ?? source[key]);
            const fieldInput = input('hidden');
            fieldInput.name = `NewTask.${key}`;
            fieldInput.value = source[key];
            hidden[key] = fieldInput;
            form.append(fieldInput);
        });
        hidden.StageId.value = stageId;
        const taskIdRaw = input('hidden'); taskIdRaw.name = 'taskId'; taskIdRaw.value = hidden.TaskId.value; form.append(taskIdRaw);
        const anti = input('hidden'); anti.name = '__RequestVerificationToken'; anti.value = token; form.append(anti);
        const generalPanel = el('div', 'od-task-wizard-panel-content');

        const overview = section('Task', 'Only fields relevant to this task are shown.');
        const overviewGrid = el('div', 'od-element-editor-grid');
        const key = bind(input(), hidden.Key); key.required = true;
        const name = bind(input(), hidden.Name); name.required = true;
        const kind = bind(select(['Messaging']), hidden.Kind);
        const dispatch = bind(select(['FireAndForget', 'FireAndWaitCallback']), hidden.DispatchType);
        const onError = bind(select(['Continue', 'Stop', 'StopAndCompensate']), hidden.OnErrorPolicy);
        const enabled = bind(input('checkbox'), hidden.IsEnabled);
        const notes = bind(document.createElement('textarea'), hidden.Notes);
        overviewGrid.append(
            field('Key', key),
            field('Name', name),
            field('Task type', kind),
            field('Dispatch', dispatch),
            field('On error', onError),
            toggleField('Available for execution', 'The runtime can schedule and dispatch this task.', enabled),
            field('Notes', notes, true));
        overview.append(overviewGrid);
        generalPanel.append(overview);

        const configuration = section('Operation', 'Only configuration for the selected task type is shown.');
        const messagingGrid = el('div', 'od-element-editor-grid');
        const topic = bind(input(), hidden.MessagingTopic);
        const routingScope = bind(input(), hidden.MessagingRoutingScope);
        routingScope.placeholder = 'Provider default';
        routingScope.title = 'Optional subscription, exchange, or equivalent provider routing scope.';
        const version = bind(input(), hidden.MessagingVersion);
        messagingGrid.append(
            field('Subscription / exchange (optional)', routingScope, true),
            field('Topic', topic, true),
            field('Message version', version));
        const httpGrid = el('div', 'od-element-editor-grid');
        const httpBase = bind(input(), hidden.HttpBaseUrlVariableRef);
        const httpPath = bind(input(), hidden.HttpRelativePath);
        const httpMethod = bind(select(['GET', 'POST', 'PUT', 'PATCH', 'DELETE']), hidden.HttpMethod);
        const httpStatuses = bind(input(), hidden.HttpExpectedStatusCodes);
        const httpSync = bind(input('checkbox'), hidden.HttpAllowSyncResponse);
        httpGrid.append(field('Base URL variable', httpBase), field('Relative path', httpPath, true), field('Method', httpMethod), field('Expected status codes', httpStatuses), field('Allow synchronous response', httpSync));
        const pluginGrid = el('div', 'od-element-editor-grid');
        const pluginId = bind(input(), hidden.PluginId);
        pluginGrid.append(field('Plugin id', pluginId, true));
        const approvalInfo = el('div', 'od-element-editor-empty');
        approvalInfo.append(el('i', 'bi bi-person-check'), el('strong', '', 'Human approval'), el('span', '', 'The runtime pauses until an authorized decision is received.'));
        configuration.append(messagingGrid, httpGrid, pluginGrid, approvalInfo);
        generalPanel.append(configuration);

        const schemaBinding = section('Schema binding', 'Optional KnOwl contract associated with the task payload.');
        const messagingSchemaGrid = el('div', 'od-element-editor-grid');
        const messagingContract = bind(input(), hidden.MessagingSchemaContractKey);
        const messagingContractVersion = bind(input(), hidden.MessagingSchemaContractVersion);
        messagingContract.id = `task_messaging_schema_${Date.now().toString(36)}`;
        messagingContractVersion.id = `${messagingContract.id}_version`;
        messagingContract.dataset.schemaContractKey = 'true';
        messagingContract.dataset.schemaContractKind = 'Command';
        messagingContract.dataset.schemaVersionTarget = messagingContractVersion.id;
        messagingSchemaGrid.append(field('Command key', messagingContract), field('Command version', messagingContractVersion));
        const httpSchemaGrid = el('div', 'od-element-editor-grid');
        const httpContract = bind(input(), hidden.HttpSchemaContractKey);
        const httpContractVersion = bind(input(), hidden.HttpSchemaContractVersion);
        httpContract.id = `task_http_schema_${Date.now().toString(36)}`;
        httpContractVersion.id = `${httpContract.id}_version`;
        httpContract.dataset.schemaContractKey = 'true';
        httpContract.dataset.schemaContractKind = 'CommandRequest';
        httpContract.dataset.schemaVersionTarget = httpContractVersion.id;
        httpSchemaGrid.append(field('Contract key', httpContract), field('Contract version', httpContractVersion));
        schemaBinding.append(messagingSchemaGrid, httpSchemaGrid);
        generalPanel.append(schemaBinding);

        const syncSchemaBindings = () => {
            hidden.HasMessagingSchemaValidation.value = String(Boolean(messagingContract.value.trim()));
            hidden.HasHttpSchemaValidation.value = String(Boolean(httpContract.value.trim()));
        };
        messagingContract.addEventListener('input', syncSchemaBindings);
        httpContract.addEventListener('input', syncSchemaBindings);

        const retryStrategy = bind(select(['Fixed']), hidden.RetryStrategyType);
        const retries = bind(input('number'), hidden.RetryMaxRetries); retries.min = '0';
        const retryDelay = bind(input('number'), hidden.RetryDelaySeconds); retryDelay.min = '0'; retryDelay.step = '.1';
        const retryCodes = chipEditor(hidden.RetryableErrorCodes.value, value => { hidden.RetryableErrorCodes.value = value; });
        const timeoutSeconds = bind(input('number'), hidden.TimeoutSeconds); timeoutSeconds.min = '1'; timeoutSeconds.step = '.1';
        const timeoutBehavior = bind(select(['Fail', 'Wait', 'Reconcile']), hidden.TimeoutBehavior);
        const timeoutError = bind(input(), hidden.TimeoutFailErrorCode);
        const timeoutWait = bind(input('number'), hidden.TimeoutWaitSeconds); timeoutWait.min = '1';
        const timeoutAction = bind(select(['Block', 'Continue', 'Compensate']), hidden.TimeoutAction);
        const reconcileRetries = bind(input('number'), hidden.TimeoutReconcileRetries); reconcileRetries.min = '0';
        const reconcileDelay = bind(input('number'), hidden.TimeoutReconcileDelaySeconds); reconcileDelay.min = '0'; reconcileDelay.step = '.1';
        const reconcileStrategy = bind(select(['Fixed']), hidden.TimeoutReconcileRetryStrategyType);
        const reconcileCodes = chipEditor(hidden.TimeoutReconcileRetryableErrorCodes.value, value => { hidden.TimeoutReconcileRetryableErrorCodes.value = value; });
        const retryPolicy = policyEditor(
            'Retry policy',
            'Control how transient failures are retried before the task is considered unsuccessful.',
            'bi-arrow-repeat',
            hidden.HasRetryPolicy.value === 'true',
            [field('Strategy', retryStrategy, false, 'Default: Fixed.'), field('Retries', retries, false, 'Default: 0 retries after the original attempt.'), field('Delay in seconds', retryDelay, false, 'Default: 1 second.'), field('Retryable error codes', retryCodes.element, true)],
            configured => { hidden.HasRetryPolicy.value = String(configured); });
        warnZeroRetries(retryPolicy, retries);
        const timeoutPolicy = policyEditor(
            'Timeout policy',
            'Define what happens when the task does not complete within its expected window.',
            'bi-clock-history',
            hidden.HasTimeoutPolicy.value === 'true',
            [field('Timeout in seconds', timeoutSeconds), field('Behavior', timeoutBehavior), field('Failure code', timeoutError), field('Wait in seconds', timeoutWait), field('Timeout action', timeoutAction), field('Reconcile strategy', reconcileStrategy), field('Reconcile retries', reconcileRetries), field('Reconcile delay', reconcileDelay), field('Reconcile error codes', reconcileCodes.element, true)],
            configured => { hidden.HasTimeoutPolicy.value = String(configured); });

        const refreshKind = () => {
            const current = kind.value;
            messagingGrid.hidden = current !== 'Messaging';
            httpGrid.hidden = current !== 'Http';
            pluginGrid.hidden = current !== 'Plugin';
            approvalInfo.hidden = current !== 'HumanApproval';
            messagingSchemaGrid.hidden = current !== 'Messaging';
            httpSchemaGrid.hidden = current !== 'Http';
            schemaBinding.hidden = !['Messaging', 'Http'].includes(current);
            topic.required = current === 'Messaging';
            version.required = current === 'Messaging';
            httpBase.required = current === 'Http';
            httpPath.required = current === 'Http';
            pluginId.required = current === 'Plugin';
        };
        kind.addEventListener('change', refreshKind);
        refreshKind();

        form.append(taskWizard([
            { title: 'General', element: generalPanel, status: () => 'Task configuration' },
            { title: 'Retry policy', element: retryPolicy.element, status: () => retryPolicy.state.value ? 'Configured' : 'Optional', onStatusChanged: retryPolicy.onStateChanged },
            { title: 'Timeout policy', element: timeoutPolicy.element, status: () => timeoutPolicy.state.value ? 'Configured' : 'Optional', onStatusChanged: timeoutPolicy.onStateChanged }
        ]));

        const footer = el('footer', 'od-element-editor-footer');
        const status = el('span', 'od-item-meta', 'Unsaved changes remain local until Save.');
        const buttons = el('div');
        const save = el('button', 'z-button z-button-primary', 'Save task'); save.type = 'submit';
        buttons.append(save); footer.append(status, buttons); form.append(footer);

        form.addEventListener('submit', async event => {
            event.preventDefault();
            syncSchemaBindings();
            save.disabled = true; status.textContent = 'Saving…';
            try {
                const response = await fetch(actionUrl, {
                    method: 'POST',
                    headers: { ...(token ? { RequestVerificationToken: token } : {}), Accept: 'application/json', 'X-Requested-With': 'XMLHttpRequest' },
                    body: new FormData(form)
                });
                if (!response.ok) throw new Error((await response.text()) || 'The task could not be saved.');
                status.textContent = 'Saved';
                await refreshRoadmap('forward');
                closeEditor();
                notify('Task saved.', 'success');
            } catch (error) {
                status.textContent = error.message || 'The task could not be saved.';
                save.disabled = false;
            }
        });
        window.setTimeout(() => window.OrchestratorSchemaContracts?.attachAll(form), 0);
        return form;
    };

    const openTaskEditor = async (taskId, stageId, create = false) => {
        if (!canEdit && create) return;
        const stageUrl = workspace.dataset.stagePageTemplate.replace('__stageId__', encodeURIComponent(stageId));
        const saveUrl = handlerUrl(stageUrl, 'CreateTask');
        let payload = {};
        let parallelGroups = [];
        const groupsResponse = await fetch(`${handlerUrl(stageUrl, 'ParallelGroups')}&stageId=${encodeURIComponent(stageId)}`);
        if (groupsResponse.ok) parallelGroups = await groupsResponse.json();
        if (!create) {
            try {
                const response = await fetch(`${handlerUrl(stageUrl, 'TaskForEdit')}&taskId=${encodeURIComponent(taskId)}`);
                if (!response.ok) throw new Error('The task configuration could not be loaded.');
                payload = await response.json();
            } catch (error) {
                const failure = el('div', 'od-element-editor-empty');
                failure.append(el('i', 'bi bi-exclamation-triangle'), el('strong', '', 'Task unavailable'), el('span', '', error.message));
                openEditor('Task', 'Task unavailable', failure);
                return;
            }
        }
        openEditor(create ? 'New task' : 'Edit task', create ? 'Create task' : (value(payload, 'Name', '') || value(payload, 'Key', 'Task')), createTaskForm(payload, stageId, saveUrl, parallelGroups));
        if (!canEdit) editorBody.querySelectorAll('input, select, textarea, button[type="submit"]').forEach(control => control.disabled = true);
    };

    const createForwardStageForm = payload => {
        const form = el('div', 'od-element-editor-form');
        const overview = section('Stage', 'Stages define execution boundaries; tasks remain visible and editable on the canvas.');
        const grid = el('div', 'od-element-editor-grid');
        const stageId = value(payload, 'stageId', '');
        const key = setControlValue(input(), value(payload, 'key', '')); key.required = true;
        const name = setControlValue(input(), value(payload, 'name', '')); name.required = true;
        const description = setControlValue(document.createElement('textarea'), value(payload, 'description', ''));
        const enabled = checkbox(value(payload, 'isEnabled', true));
        grid.append(field('Key', key), field('Name', name), field('Description', description, true), field('Available for execution', enabled));
        overview.append(grid); form.append(overview);
        const conditionDsl = setControlValue(document.createElement('textarea'), value(payload, 'conditionExpression', 'true'));
        const condition = { state: { value: Boolean(value(payload, 'hasExecutionCondition', false)) } };
        form.append(editorFooter(stageId ? 'Save stage' : 'Create stage', async () => {
            if (!key.value.trim() || !name.value.trim()) throw new Error('Capture the stage key and name.');
            const before = {
                versionId, stageId, key: value(payload, 'key', ''), name: value(payload, 'name', ''),
                description: value(payload, 'description', ''), isEnabled: value(payload, 'isEnabled', true),
                hasExecutionCondition: value(payload, 'hasExecutionCondition', false),
                conditionExpression: value(payload, 'conditionExpression', 'true')
            };
            const after = {
                versionId, stageId, key: key.value, name: name.value, description: description.value,
                isEnabled: enabled.checked, hasExecutionCondition: condition.state.value, conditionExpression: conditionDsl.value
            };
            await postJson(workspace.dataset.saveStageUrl, after);
            return stageId ? {
                label: 'stage edit',
                undo: async () => { await postJson(workspace.dataset.saveStageUrl, before); await refreshRoadmap('forward'); },
                redo: async () => { await postJson(workspace.dataset.saveStageUrl, after); await refreshRoadmap('forward'); }
            } : null;
        }));
        return form;
    };

    const openForwardStageEditor = async (stageId = '') => {
        let payload = { isEnabled: true, conditionExpression: 'true' };
        if (stageId) {
            const url = new URL(window.location.href);
            url.searchParams.set('handler', 'StageForEdit');
            url.searchParams.set('stageId', stageId);
            const response = await fetch(url);
            if (!response.ok) throw new Error('The stage configuration could not be loaded.');
            payload = await response.json();
            const stageUrl = workspace.dataset.stagePageTemplate.replace('__stageId__', encodeURIComponent(stageId));
            const groupsResponse = await fetch(`${handlerUrl(stageUrl, 'ParallelGroups')}&stageId=${encodeURIComponent(stageId)}`);
            payload.parallelGroups = groupsResponse.ok ? await groupsResponse.json() : [];
        }
        openEditor(stageId ? 'Edit stage' : 'New stage', value(payload, 'name', '') || value(payload, 'key', '') || 'Create stage', createForwardStageForm(payload));
        if (!canEdit) editorBody.querySelectorAll('input, select, textarea, button').forEach(control => control.disabled = true);
    };

    const triggerDefaults = {
        TriggerId: '', Key: '', TriggerType: 'Event', Description: '', IsEnabled: true,
        EventTopic: '', EventVersion: '1.0.0', HasEventSchemaValidation: false,
        EventSchemaContractKey: '', EventSchemaContractVersion: '1.0.0', EventSchemaRegistryProviderId: '', EventSchemaStrictMode: false,
        HasEventValidation: false, EventValidationDsl: '', EventValidationErrorCode: 'TriggerValidationFailed',
        HasCompensation: false, CompensationKind: 'Messaging', CompensationDispatchType: 'FireAndForget', CompensationOnErrorPolicy: 'Stop',
        CompensationMessagingTopic: '', CompensationMessagingRoutingScope: '', CompensationMessagingVersion: '1.0.0', HasCompensationSchemaValidation: false,
        CompensationSchemaContractKey: '', CompensationSchemaContractVersion: '1.0.0', CompensationSchemaRegistryProviderId: '', CompensationSchemaStrictMode: false,
        HasCompensationExecutionCondition: false, CompensationConditionDslExpression: 'true', HasCompensationTransformation: false,
        CompensationTransformationDsl: '', HasCompensationRetryPolicy: false, CompensationRetryStrategyType: 'Fixed', CompensationRetryMaxRetries: 0,
        CompensationRetryDelaySeconds: 1, CompensationRetryableErrorCodes: '', CompensationRetryStopOnNonRetryableError: false,
        HasCompensationTimeoutPolicy: false, CompensationTimeoutSeconds: 30, CompensationTimeoutBehavior: 'Fail', CompensationTimeoutFailErrorCode: 'TIMEOUT',
        CompensationTimeoutWaitSeconds: 15, CompensationTimeoutAction: 'Block', CompensationTimeoutReconcileRetryStrategyType: 'Fixed',
        CompensationTimeoutReconcileRetries: 3, CompensationTimeoutReconcileDelaySeconds: 5, CompensationTimeoutReconcileRetryableErrorCodes: '',
        CompensationTimeoutReconcileStopOnNonRetryableError: false
    };

    const createTriggerForm = payload => {
        const model = {};
        Object.entries(triggerDefaults).forEach(([name, fallback]) => model[name] = value(payload, name, fallback));
        const originalModel = { ...model };
        const form = el('div', 'od-element-editor-form');
        const overview = section('Trigger', 'Identity and availability of this orchestration input.');
        const grid = el('div', 'od-element-editor-grid');
        const key = setControlValue(input(), model.Key); key.required = true;
        const triggerType = setControlValue(select(['Event']), model.TriggerType || 'Event');
        const description = setControlValue(input(), model.Description);
        const enabled = checkbox(model.IsEnabled);
        grid.append(
            field('Key', key),
            field('Trigger type', triggerType),
            field('Description', description, true),
            toggleField('Accept inputs', 'The runtime can receive new inputs through this trigger.', enabled, true)
        );
        overview.append(grid); form.append(overview);

        const origin = section('Origin', 'The trigger type determines which source fields are required.');
        const eventGrid = el('div', 'od-element-editor-grid');
        const topic = setControlValue(input(), model.EventTopic); topic.required = true;
        const version = setControlValue(input(), model.EventVersion); version.required = true;
        eventGrid.append(field('Topic', topic), field('Version', version));
        const unsupported = el('div', 'od-element-editor-empty od-trigger-type-empty');
        unsupported.append(
            el('i', 'bi bi-exclamation-triangle'),
            el('strong', '', 'Trigger type unavailable'),
            el('span', '', 'This trigger type does not define source fields yet.')
        );
        origin.append(eventGrid, unsupported);
        form.append(origin);

        const schemaBinding = section('Schema binding', 'Optional KnOwl contract associated with the trigger input.');
        const schemaGrid = el('div', 'od-element-editor-grid');
        const contract = setControlValue(input(), model.EventSchemaContractKey);
        contract.id = `trigger_schema_contract_${Date.now().toString(36)}`;
        contract.dataset.schemaContractKey = 'true';
        contract.dataset.schemaContractKind = 'Event';
        const contractVersion = setControlValue(input(), model.EventSchemaContractVersion);
        contractVersion.id = `${contract.id}_version`;
        contract.dataset.schemaVersionTarget = contractVersion.id;
        schemaGrid.append(field('Contract key', contract), field('Contract version', contractVersion));
        schemaBinding.append(schemaGrid);
        form.append(schemaBinding);

        const refreshTriggerType = () => {
            const isEvent = triggerType.value === 'Event';
            eventGrid.hidden = !isEvent;
            schemaBinding.hidden = !isEvent;
            unsupported.hidden = isEvent;
            topic.required = isEvent;
            version.required = isEvent;
        };
        triggerType.addEventListener('change', refreshTriggerType);
        refreshTriggerType();

        form.append(editorFooter(model.TriggerId ? 'Save trigger' : 'Create trigger', async () => {
            if (!key.value.trim()) throw new Error('Capture the trigger key.');
            if (triggerType.value === 'Event' && !topic.value.trim()) throw new Error('Capture the event topic.');
            model.Key = key.value; model.TriggerType = triggerType.value;
            model.EventTopic = topic.value; model.EventVersion = version.value;
            model.Description = description.value; model.IsEnabled = enabled.checked;
            model.EventSchemaContractKey = contract.value;
            model.EventSchemaContractVersion = contractVersion.value;
            const url = new URL(workspace.dataset.saveTriggerUrl, window.location.origin);
            url.searchParams.set('orchestrationId', orchestrationId); url.searchParams.set('versionId', versionId);
            await postJson(url, model);
            const savedModel = { ...model };
            return model.TriggerId ? {
                label: 'trigger edit',
                undo: async () => { await postJson(url, originalModel); await refreshRoadmap('forward'); },
                redo: async () => { await postJson(url, savedModel); await refreshRoadmap('forward'); }
            } : null;
        }));
        window.setTimeout(() => window.OrchestratorSchemaContracts?.attachAll(form), 0);
        return form;
    };

    const openForwardTriggerEditor = async (triggerId = '') => {
        let payload = {};
        if (triggerId) {
            const url = new URL(window.location.href);
            url.searchParams.set('handler', 'TriggerForEdit');
            url.searchParams.set('triggerId', triggerId);
            const response = await fetch(url);
            if (!response.ok) throw new Error('The trigger configuration could not be loaded.');
            payload = await response.json();
        }
        openEditor(triggerId ? 'Edit trigger' : 'New trigger', value(payload, 'Key', '') || 'Create trigger', createTriggerForm(payload));
        if (!canEdit) editorBody.querySelectorAll('input, select, textarea, button').forEach(control => control.disabled = true);
    };

    const clickLegacyEditor = (selector, idAttribute, id) => {
        const button = [...document.querySelectorAll(selector)].find(candidate => candidate.dataset[idAttribute] === id);
        if (button) { button.click(); return true; }
        return false;
    };

    const editNode = async (root, node) => {
        let kind = nodeKind(node);
        let id = nodeId(node);
        const data = nodeData(node);
        if (String(data.Backbone || data.backbone || '').toLowerCase() === 'projected') {
            await activateCompensation(root, node);
            return;
        }
        if (kind === 'parallelsplit' || kind === 'paralleljoin') {
            const stageNodeId = value(node, 'ParentNodeId', '') || data['Owner stage'] || data.ownerStage || '';
            const stageId = rawId(stageNodeId, 'stage-');
            const groupId = data.Group || data.group || rawId(id, kind === 'parallelsplit' ? 'parallel-split-' : 'parallel-join-');
            if (!stageId || !groupId) return;
            await openParallelGroupEditor(currentView(root), stageId, groupId);
            return;
        }
        if (['condition', 'transformation', 'validation'].includes(kind) &&
            (data['Condition kind'] || data.conditionKind) !== 'Branch route') {
            await openGate(root, node);
            return;
        }
        if (kind === 'condition' && (data['Condition kind'] || data.conditionKind) === 'Branch route' && (data['Owner stage'] || data.ownerStage)) {
            id = data['Owner stage'] || data.ownerStage;
            node = root.roadmapController?.nodes?.get(id) || node;
            kind = nodeKind(node);
        }
        if (['condition', 'transformation', 'validation'].includes(kind) && (data['Target node'] || data.targetNode)) {
            id = data['Target node'] || data.targetNode;
            node = root.roadmapController?.nodes?.get(id) || node;
            kind = nodeKind(node);
        }
        const view = currentView(root);
        if (view === 'compensation') {
            openCompensationEditor(node);
            return;
        }
        if (kind === 'trigger') await openForwardTriggerEditor(rawId(id, 'trigger-'));
        else if (kind === 'stage') await openForwardStageEditor(rawId(id, 'stage-'));
        else if (kind === 'task') await openTaskEditor(rawId(id, 'task-'), rawId(value(node, 'ParentNodeId', ''), 'stage-'));
    };

    const checkbox = checked => {
        const element = input('checkbox');
        element.checked = Boolean(checked);
        return element;
    };
    const setControlValue = (control, controlValue) => {
        if (control.type === 'checkbox') control.checked = Boolean(controlValue);
        else control.value = controlValue ?? '';
        return control;
    };
    const editorFooter = (saveLabel, onSave, view = 'forward') => {
        const footer = el('footer', 'od-element-editor-footer');
        const status = el('span', 'od-item-meta', 'Changes are saved to this draft.');
        const buttons = el('div');
        const save = el('button', 'z-button z-button-primary', saveLabel); save.type = 'button';
        save.addEventListener('click', async () => {
            save.disabled = true; status.textContent = 'Saving…';
            try {
                const command = await onSave();
                if (command) remember(command);
                status.textContent = 'Saved';
                await refreshRoadmap(view);
                closeEditor();
                notify('Changes saved.', 'success');
            }
            catch (error) { status.textContent = error.message || 'The element could not be saved.'; save.disabled = false; }
        });
        buttons.append(save); footer.append(status, buttons);
        return footer;
    };
    const createParallelGroupForm = (payload, view, stageId) => {
        const form = el('div', 'od-element-editor-form');
        const groupId = value(payload, 'id', '');
        const overview = section('Parallel group', 'Tasks inside this boundary start from the fork and must reach the join before the flow continues.');
        const grid = el('div', 'od-element-editor-grid');
        const name = setControlValue(input(), value(payload, 'name', 'Parallel group')); name.required = true;
        const joinPolicy = setControlValue(select(['WaitAll']), value(payload, 'joinPolicy', 'WaitAll'));
        const maxAgents = setControlValue(input('number'), value(payload, 'maxParallelAgents', ''));
        maxAgents.min = '1'; maxAgents.placeholder = 'Runtime default';
        grid.append(field('Name', name, true), field('Join policy', joinPolicy), field('Maximum agents', maxAgents));
        overview.append(grid);
        form.append(overview);
        form.append(editorFooter('Save group', async () => {
            if (!name.value.trim()) throw new Error('Capture a group name.');
            const next = {
                orchestrationId, versionId, stageId, groupId,
                name: name.value.trim(), joinPolicy: joinPolicy.value,
                forwardParallelGroupId: value(payload, 'forwardParallelGroupId', ''),
                insertBeforeForwardTaskId: value(payload, 'insertBeforeForwardTaskId', ''),
                maxParallelAgents: maxAgents.value ? Number(maxAgents.value) : null
            };
            if (view === 'compensation') await postJson(workspace.dataset.saveCompensationGroupUrl, next);
            else {
                const stageUrl = workspace.dataset.stagePageTemplate.replace('__stageId__', encodeURIComponent(stageId));
                await postJson(handlerUrl(stageUrl, 'UpdateParallelGroup'), next);
            }
            return null;
        }, view));
        return form;
    };
    const openParallelGroupEditor = async (view, stageId, groupId) => {
        let payload;
        if (view === 'compensation') {
            const url = new URL(workspace.dataset.compensationElementUrl, window.location.origin);
            url.searchParams.set('handler', 'CompensationElement');
            url.searchParams.set('orchestrationId', orchestrationId);
            url.searchParams.set('versionId', versionId);
            url.searchParams.set('elementType', 'parallelGroup');
            url.searchParams.set('elementId', groupId);
            url.searchParams.set('stageId', stageId);
            const response = await fetch(url);
            if (!response.ok) throw new Error('The parallel group could not be loaded.');
            payload = await response.json();
        } else {
            const stageUrl = workspace.dataset.stagePageTemplate.replace('__stageId__', encodeURIComponent(stageId));
            const response = await fetch(`${handlerUrl(stageUrl, 'ParallelGroupForEdit')}&groupId=${encodeURIComponent(groupId)}`);
            if (!response.ok) throw new Error('The parallel group could not be loaded.');
            payload = await response.json();
        }
        openEditor('Parallel group', value(payload, 'name', 'Parallel group'), createParallelGroupForm(payload, view, stageId));
        if (!canEdit) editorBody.querySelectorAll('input, select, textarea, button').forEach(control => control.disabled = true);
    };
    const progressiveGate = (title, icon, configured, fields) => {
        const state = { value: Boolean(configured) };
        const details = el('details', 'od-element-editor-gate');
        const summary = el('summary');
        const titleWrap = el('span', 'od-element-editor-gate-title');
        titleWrap.append(el('i', `bi ${icon}`), el('span', '', title));
        const status = el('span', 'od-element-editor-gate-state');
        summary.append(titleWrap, status);
        const content = el('div', 'od-element-editor-gate-content');
        fields.forEach(item => content.append(item));
        const actions = el('div', 'od-element-editor-gate-actions');
        const toggle = el('button', 'z-button z-button-ghost'); toggle.type = 'button';
        const refresh = () => {
            status.textContent = state.value ? 'Configured' : 'Not configured';
            toggle.textContent = state.value ? 'Remove gate' : 'Add gate';
            fields.forEach(item => item.hidden = !state.value);
            if (!state.value) details.open = false;
        };
        toggle.addEventListener('click', () => { state.value = !state.value; details.open = state.value; refresh(); });
        actions.append(toggle); content.append(actions); details.append(summary, content); refresh();
        return { element: details, state };
    };

    const createCompensationStageForm = payload => {
        const form = el('div', 'od-element-editor-form');
        const overview = section('Stage', 'A compensation stage owns an ordered set of recovery tasks.');
        const grid = el('div', 'od-element-editor-grid');
        const key = setControlValue(input(), value(payload, 'key', '')); key.required = true;
        const name = setControlValue(input(), value(payload, 'name', '')); name.required = true;
        const description = setControlValue(document.createElement('textarea'), value(payload, 'description', ''));
        const enabled = checkbox(value(payload, 'isEnabled', true));
        grid.append(field('Key', key), field('Name', name), field('Description', description, true), field('Available for execution', enabled));
        overview.append(grid); form.append(overview);

        const conditionDsl = setControlValue(document.createElement('textarea'), value(payload, 'conditionExpression', 'true'));
        const condition = { state: { value: Boolean(value(payload, 'hasExecutionCondition', false)) } };

        const stageId = value(payload, 'id', '');

        form.append(editorFooter(stageId ? 'Save stage' : 'Create stage', async () => {
            if (!key.value.trim()) throw new Error('Capture a stage key.');
            const before = {
                orchestrationId, versionId, stageId, key: value(payload, 'key', ''), name: value(payload, 'name', ''),
                description: value(payload, 'description', ''), isEnabled: value(payload, 'isEnabled', true),
                insertBeforeForwardStageId: value(payload, 'insertBeforeForwardStageId', ''),
                hasExecutionCondition: value(payload, 'hasExecutionCondition', false),
                conditionExpression: value(payload, 'conditionExpression', 'true')
            };
            const after = {
                orchestrationId, versionId, stageId, key: key.value, name: name.value,
                description: description.value, isEnabled: enabled.checked,
                insertBeforeForwardStageId: value(payload, 'insertBeforeForwardStageId', ''),
                hasExecutionCondition: condition.state.value, conditionExpression: conditionDsl.value
            };
            await postJson(workspace.dataset.saveCompensationStageUrl, after);
            return stageId ? {
                label: 'recovery stage edit',
                undo: async () => { await postJson(workspace.dataset.saveCompensationStageUrl, before); await refreshRoadmap('compensation'); },
                redo: async () => { await postJson(workspace.dataset.saveCompensationStageUrl, after); await refreshRoadmap('compensation'); }
            } : null;
        }, 'compensation'));
        return form;
    };

    const createCompensationTaskForm = payload => {
        const form = el('div', 'od-element-editor-form');
        const generalPanel = el('div', 'od-task-wizard-panel-content');
        const taskId = value(payload, 'id', '');
        const stageId = value(payload, 'stageId', '');
        const overview = section('Task', 'Destination and execution behavior for this compensation operation.');
        const grid = el('div', 'od-element-editor-grid');
        const key = setControlValue(input(), value(payload, 'key', '')); key.required = true;
        const name = setControlValue(input(), value(payload, 'name', ''));
        const taskKind = setControlValue(select(['Messaging']), value(payload, 'taskKind', 'Messaging'));
        const dispatch = setControlValue(select(['FireAndForget', 'FireAndWaitCallback']), value(payload, 'dispatchType', 'FireAndForget'));
        const onError = setControlValue(select(['Stop', 'Continue']), value(payload, 'onErrorPolicy', 'Stop'));
        const parallelGroupId = value(payload, 'parallelGroupId', '');
        const notes = setControlValue(document.createElement('textarea'), value(payload, 'notes', ''));
        const enabled = checkbox(value(payload, 'isEnabled', true));
        grid.append(
            field('Key', key),
            field('Name', name),
            field('Task type', taskKind),
            field('Dispatch', dispatch),
            field('On error', onError),
            toggleField('Available for execution', 'The runtime can schedule and dispatch this task.', enabled),
            field('Notes', notes, true));
        overview.append(grid); generalPanel.append(overview);

        const configuration = section('Operation', 'Messaging destination used by this recovery task.');
        const messagingGrid = el('div', 'od-element-editor-grid');
        const topic = setControlValue(input(), value(payload, 'topic', ''));
        const routingScope = setControlValue(input(), value(payload, 'routingScope', ''));
        routingScope.placeholder = 'Provider default';
        routingScope.title = 'Optional subscription, exchange, or equivalent provider routing scope.';
        const version = setControlValue(input(), value(payload, 'messagingVersion', '1.0.0'));
        messagingGrid.append(
            field('Subscription / exchange (optional)', routingScope, true),
            field('Topic', topic, true),
            field('Message version', version));
        const httpGrid = el('div', 'od-element-editor-grid');
        const httpBase = setControlValue(input(), value(payload, 'httpBaseUrlVariableRef', ''));
        const httpPath = setControlValue(input(), value(payload, 'httpRelativePath', ''));
        const httpMethod = setControlValue(select(['GET', 'POST', 'PUT', 'PATCH', 'DELETE']), value(payload, 'httpMethod', 'POST'));
        const httpStatuses = setControlValue(input(), value(payload, 'httpExpectedStatusCodes', '200'));
        const httpSync = checkbox(value(payload, 'httpAllowSyncResponse', false));
        httpGrid.append(field('Base URL variable', httpBase), field('Relative path', httpPath, true), field('Method', httpMethod), field('Expected status codes', httpStatuses), field('Allow synchronous response', httpSync));
        const pluginGrid = el('div', 'od-element-editor-grid');
        const pluginId = setControlValue(input(), value(payload, 'pluginId', ''));
        pluginGrid.append(field('Plugin id', pluginId, true));
        const approvalInfo = el('div', 'od-element-editor-empty');
        approvalInfo.append(el('i', 'bi bi-person-check'), el('strong', '', 'Human approval'), el('span', '', 'The compensation path pauses until an authorized decision is received.'));
        configuration.append(messagingGrid, httpGrid, pluginGrid, approvalInfo); generalPanel.append(configuration);

        const conditionDsl = setControlValue(document.createElement('textarea'), value(payload, 'conditionExpression', 'true'));
        const transformationDsl = setControlValue(document.createElement('textarea'), value(payload, 'transformationDsl', ''));
        const requestDsl = setControlValue(document.createElement('textarea'), value(payload, 'requestValidationDsl', ''));
        const requestError = setControlValue(input(), value(payload, 'requestValidationErrorCode', 'RequestValidationFailed'));
        const responseDsl = setControlValue(document.createElement('textarea'), value(payload, 'responseValidationDsl', ''));
        const responseError = setControlValue(input(), value(payload, 'responseValidationErrorCode', 'ResponseValidationFailed'));
        const condition = { state: { value: Boolean(value(payload, 'hasExecutionCondition', false)) } };
        const transformation = { state: { value: Boolean(value(payload, 'hasTransformation', false)) } };
        const requestValidation = { state: { value: Boolean(value(payload, 'hasRequestValidation', false)) } };
        const responseValidation = { state: { value: Boolean(value(payload, 'hasResponseValidation', false)) } };
        const messagingContract = setControlValue(input(), value(payload, 'messagingSchemaContractKey', ''));
        const messagingContractVersion = setControlValue(input(), value(payload, 'messagingSchemaContractVersion', '1.0.0'));
        const messagingProvider = setControlValue(input(), value(payload, 'messagingSchemaRegistryProviderId', ''));
        const messagingStrict = checkbox(value(payload, 'messagingSchemaStrictMode', false));
        const messagingSchema = { state: { value: Boolean(value(payload, 'hasMessagingSchemaValidation', false)) } };
        const httpContract = setControlValue(input(), value(payload, 'httpSchemaContractKey', ''));
        const httpContractVersion = setControlValue(input(), value(payload, 'httpSchemaContractVersion', '1.0.0'));
        const httpProvider = setControlValue(input(), value(payload, 'httpSchemaRegistryProviderId', ''));
        const httpStrict = checkbox(value(payload, 'httpSchemaStrictMode', false));
        const httpSchema = { state: { value: Boolean(value(payload, 'hasHttpSchemaValidation', false)) } };

        const schemaBinding = section('Schema binding', 'Optional KnOwl contract associated with the task payload.');
        const messagingSchemaGrid = el('div', 'od-element-editor-grid');
        messagingContract.id = `compensation_task_messaging_schema_${Date.now().toString(36)}`;
        messagingContractVersion.id = `${messagingContract.id}_version`;
        messagingContract.dataset.schemaContractKey = 'true';
        messagingContract.dataset.schemaContractKind = 'Command';
        messagingContract.dataset.schemaVersionTarget = messagingContractVersion.id;
        messagingSchemaGrid.append(field('Command key', messagingContract), field('Command version', messagingContractVersion));
        const httpSchemaGrid = el('div', 'od-element-editor-grid');
        httpContract.id = `compensation_task_http_schema_${Date.now().toString(36)}`;
        httpContractVersion.id = `${httpContract.id}_version`;
        httpContract.dataset.schemaContractKey = 'true';
        httpContract.dataset.schemaContractKind = 'CommandRequest';
        httpContract.dataset.schemaVersionTarget = httpContractVersion.id;
        httpSchemaGrid.append(field('Contract key', httpContract), field('Contract version', httpContractVersion));
        schemaBinding.append(messagingSchemaGrid, httpSchemaGrid);
        generalPanel.append(schemaBinding);
        const syncSchemaBindings = () => {
            messagingSchema.state.value = Boolean(messagingContract.value.trim());
            httpSchema.state.value = Boolean(httpContract.value.trim());
        };
        messagingContract.addEventListener('input', syncSchemaBindings);
        httpContract.addEventListener('input', syncSchemaBindings);

        const retryStrategy = setControlValue(select(['Fixed']), value(payload, 'retryStrategyType', 'Fixed'));
        const retries = setControlValue(input('number'), value(payload, 'retryMaxRetries', 0)); retries.min = '0';
        const retryDelay = setControlValue(input('number'), value(payload, 'retryDelaySeconds', 1)); retryDelay.min = '0'; retryDelay.step = '.1';
        const retryCodes = chipEditor(value(payload, 'retryableErrorCodes', ''));
        const retryStop = checkbox(value(payload, 'retryStopOnNonRetryableError', false));
        const timeoutSeconds = setControlValue(input('number'), value(payload, 'timeoutSeconds', 30)); timeoutSeconds.min = '1';
        const timeoutBehavior = setControlValue(select(['Fail', 'Wait', 'Reconcile']), value(payload, 'timeoutBehavior', 'Fail'));
        const timeoutError = setControlValue(input(), value(payload, 'timeoutFailErrorCode', 'TIMEOUT'));
        const timeoutWait = setControlValue(input('number'), value(payload, 'timeoutWaitSeconds', 15)); timeoutWait.min = '1';
        const timeoutAction = setControlValue(select(['Block', 'Continue', 'Compensate']), value(payload, 'timeoutAction', 'Block'));
        const reconcileRetries = setControlValue(input('number'), value(payload, 'timeoutReconcileRetries', 3)); reconcileRetries.min = '0';
        const reconcileDelay = setControlValue(input('number'), value(payload, 'timeoutReconcileDelaySeconds', 5)); reconcileDelay.min = '0'; reconcileDelay.step = '.1';
        const reconcileStrategy = setControlValue(select(['Fixed']), value(payload, 'timeoutReconcileRetryStrategyType', 'Fixed'));
        const reconcileCodes = chipEditor(value(payload, 'timeoutReconcileRetryableErrorCodes', ''));
        const retry = policyEditor(
            'Retry policy',
            'Control how transient failures are retried before the recovery task is considered unsuccessful.',
            'bi-arrow-repeat',
            value(payload, 'hasRetryPolicy', false),
            [field('Strategy', retryStrategy, false, 'Default: Fixed.'), field('Retries', retries, false, 'Default: 0 retries after the original attempt.'), field('Delay in seconds', retryDelay, false, 'Default: 1 second.'), field('Retryable errors', retryCodes.element, true), toggleField('Stop on non-retryable error', 'Do not retry errors outside the configured list.', retryStop, true)]);
        warnZeroRetries(retry, retries);
        const timeout = policyEditor(
            'Timeout policy',
            'Define what happens when the recovery task does not complete within its expected window.',
            'bi-clock-history',
            value(payload, 'hasTimeoutPolicy', false),
            [field('Timeout in seconds', timeoutSeconds), field('Behavior', timeoutBehavior), field('Failure code', timeoutError), field('Wait in seconds', timeoutWait), field('Timeout action', timeoutAction), field('Reconcile strategy', reconcileStrategy), field('Reconcile retries', reconcileRetries), field('Reconcile delay', reconcileDelay), field('Reconcile errors', reconcileCodes.element, true)]);

        const refreshKind = () => {
            const current = taskKind.value;
            messagingGrid.hidden = current !== 'Messaging';
            httpGrid.hidden = current !== 'Http';
            pluginGrid.hidden = current !== 'Plugin';
            approvalInfo.hidden = current !== 'HumanApproval';
            messagingSchemaGrid.hidden = current !== 'Messaging';
            httpSchemaGrid.hidden = current !== 'Http';
            schemaBinding.hidden = !['Messaging', 'Http'].includes(current);
            topic.required = current === 'Messaging';
            version.required = current === 'Messaging';
            httpBase.required = current === 'Http';
            httpPath.required = current === 'Http';
            pluginId.required = current === 'Plugin';
        };
        taskKind.addEventListener('change', refreshKind); refreshKind();

        const relationsSection = section('Compensation links', 'Linked forward elements determine when this recovery task becomes eligible.');
        const relationCatalog = new Map();
        const selectedRelations = new Set(value(payload, 'relations', []) || []);
        (value(payload, 'forwardElements', []) || []).forEach(item => {
            const relationValue = `${value(item, 'type', 'Task')}:${value(item, 'id', '')}`;
            relationCatalog.set(relationValue, value(item, 'label', relationValue));
        });
        const relationEditor = el('div', 'od-link-editor');
        const relationChips = el('div', 'od-chip-editor od-link-chips');
        const relationPicker = select([]);
        const addRelation = el('button', 'z-button z-button-secondary', 'Add link'); addRelation.type = 'button';
        const renderRelations = () => {
            relationChips.replaceChildren();
            selectedRelations.forEach(relationValue => {
                const chip = el('span', 'od-input-chip');
                chip.append(document.createTextNode(relationCatalog.get(relationValue) || relationValue));
                const remove = el('button', 'od-chip-remove', '×'); remove.type = 'button';
                remove.setAttribute('aria-label', `Remove ${relationCatalog.get(relationValue) || relationValue}`);
                remove.addEventListener('click', () => { selectedRelations.delete(relationValue); renderRelations(); });
                chip.append(remove); relationChips.append(chip);
            });
            if (selectedRelations.size === 0)
                relationChips.append(el('span', 'od-item-meta', 'Standalone recovery task'));
            relationPicker.replaceChildren();
            const placeholder = document.createElement('option'); placeholder.value = ''; placeholder.textContent = 'Select a forward element';
            relationPicker.append(placeholder);
            relationCatalog.forEach((label, relationValue) => {
                if (selectedRelations.has(relationValue)) return;
                const option = document.createElement('option'); option.value = relationValue; option.textContent = label;
                relationPicker.append(option);
            });
            addRelation.disabled = relationPicker.options.length <= 1;
        };
        addRelation.addEventListener('click', () => {
            if (!relationPicker.value) return;
            selectedRelations.add(relationPicker.value);
            renderRelations();
        });
        const pickerRow = el('div', 'od-link-picker'); pickerRow.append(relationPicker, addRelation);
        relationEditor.append(relationChips, pickerRow); renderRelations();
        const activation = setControlValue(select(['AnyCompleted', 'AllCompleted']), value(payload, 'activationPolicy', 'AnyCompleted'));
        relationsSection.append(relationEditor, field('Activation policy', activation)); generalPanel.append(relationsSection);

        form.append(taskWizard([
            { title: 'General', element: generalPanel, status: () => 'Task configuration' },
            { title: 'Retry policy', element: retry.element, status: () => retry.state.value ? 'Configured' : 'Optional', onStatusChanged: retry.onStateChanged },
            { title: 'Timeout policy', element: timeout.element, status: () => timeout.state.value ? 'Configured' : 'Optional', onStatusChanged: timeout.onStateChanged }
        ]));

        form.append(editorFooter(taskId ? 'Save task' : 'Create task', async () => {
            if (!key.value.trim()) throw new Error('Capture the task key.');
            if (taskKind.value === 'Messaging' && !topic.value.trim()) throw new Error('Capture the messaging destination.');
            if (taskKind.value === 'Http' && (!httpBase.value.trim() || !httpPath.value.trim())) throw new Error('Capture the HTTP base URL variable and relative path.');
            if (taskKind.value === 'Plugin' && !pluginId.value.trim()) throw new Error('Capture the plugin id.');
            syncSchemaBindings();
            await postJson(workspace.dataset.saveCompensationTaskUrl, {
                orchestrationId, versionId, stageId, taskId, key: key.value, name: name.value,
                notes: notes.value, taskKind: taskKind.value, dispatchType: dispatch.value,
                topic: topic.value, routingScope: routingScope.value, messagingVersion: version.value,
                hasMessagingSchemaValidation: messagingSchema.state.value, messagingSchemaContractKey: messagingContract.value,
                messagingSchemaContractVersion: messagingContractVersion.value, messagingSchemaRegistryProviderId: messagingProvider.value,
                messagingSchemaStrictMode: messagingStrict.checked,
                httpBaseUrlVariableRef: httpBase.value, httpRelativePath: httpPath.value, httpMethod: httpMethod.value,
                httpExpectedStatusCodes: httpStatuses.value, httpAllowSyncResponse: httpSync.checked,
                hasHttpSchemaValidation: httpSchema.state.value, httpSchemaContractKey: httpContract.value,
                httpSchemaContractVersion: httpContractVersion.value, httpSchemaRegistryProviderId: httpProvider.value,
                httpSchemaStrictMode: httpStrict.checked, pluginId: pluginId.value,
                parallelGroupId, insertBeforeForwardTaskId: value(payload, 'insertBeforeForwardTaskId', ''),
                onErrorPolicy: onError.value, isEnabled: enabled.checked,
                hasExecutionCondition: condition.state.value, conditionExpression: conditionDsl.value,
                hasTransformation: transformation.state.value, transformationDsl: transformationDsl.value,
                hasRequestValidation: requestValidation.state.value, requestValidationDsl: requestDsl.value,
                requestValidationErrorCode: requestError.value,
                hasResponseValidation: responseValidation.state.value, responseValidationDsl: responseDsl.value,
                responseValidationErrorCode: responseError.value,
                hasRetryPolicy: retry.state.value, retryMaxRetries: Number(retries.value || 0),
                retryStrategyType: retryStrategy.value, retryDelaySeconds: Number(retryDelay.value || 0), retryableErrorCodes: retryCodes.value(), retryStopOnNonRetryableError: retryStop.checked,
                hasTimeoutPolicy: timeout.state.value, timeoutSeconds: Number(timeoutSeconds.value || 30),
                timeoutBehavior: timeoutBehavior.value, timeoutFailErrorCode: timeoutError.value,
                timeoutWaitSeconds: Number(timeoutWait.value || 15), timeoutAction: timeoutAction.value,
                timeoutReconcileRetryStrategyType: reconcileStrategy.value, timeoutReconcileRetries: Number(reconcileRetries.value || 0), timeoutReconcileDelaySeconds: Number(reconcileDelay.value || 0), timeoutReconcileRetryableErrorCodes: reconcileCodes.value(),
                relations: [...selectedRelations], activationPolicy: activation.value
            });
        }, 'compensation'));
        window.setTimeout(() => window.OrchestratorSchemaContracts?.attachAll(form), 0);
        return form;
    };

    const openCompensationElement = async (kind, elementId = '', stageId = '') => {
        const url = new URL(workspace.dataset.compensationElementUrl, window.location.origin);
        url.searchParams.set('handler', 'CompensationElement');
        url.searchParams.set('orchestrationId', orchestrationId);
        url.searchParams.set('versionId', versionId);
        url.searchParams.set('elementType', kind);
        if (elementId) url.searchParams.set('elementId', elementId);
        if (stageId) url.searchParams.set('stageId', stageId);
        try {
            const response = await fetch(url);
            if (!response.ok) throw new Error((await response.text()) || 'The compensation element could not be loaded.');
            const payload = await response.json();
            const title = value(payload, 'name', '') || value(payload, 'key', '') || (kind === 'stage' ? 'New compensation stage' : 'New compensation task');
            openEditor(kind === 'stage' ? 'Compensation stage' : 'Compensation task', title,
                kind === 'stage' ? createCompensationStageForm(payload) : createCompensationTaskForm(payload));
            if (!canEdit) editorBody.querySelectorAll('input, select, textarea, button').forEach(control => control.disabled = true);
        } catch (error) {
            const failure = el('div', 'od-element-editor-empty');
            failure.append(el('i', 'bi bi-exclamation-triangle'), el('strong', '', 'Configuration unavailable'), el('span', '', error.message));
            openEditor('Compensation', 'Configuration', failure);
        }
    };

    const openCompensationEditor = node => {
        const configuredElement = String(nodeData(node)['Editor element'] || nodeData(node).editorElement || '').toLowerCase();
        const kind = configuredElement === 'stage' || (!configuredElement && nodeKind(node) === 'stage') ? 'stage' : 'task';
        const prefix = kind === 'stage' ? 'stage-' : 'task-';
        const stageId = kind === 'task' ? rawId(value(node, 'ParentNodeId', ''), 'stage-') : '';
        return openCompensationElement(kind, rawId(nodeId(node), prefix), stageId);
    };

    const activateCompensation = async (root, node) => {
        if (!canEdit) return;
        const data = nodeData(node);
        const forwardNodeId = data['Forward node'] || data.forwardNode || nodeId(node);
        if (!forwardNodeId) throw new Error('The forward anchor could not be identified.');
        const response = await postJson(workspace.dataset.activateCompensationUrl, {
            orchestrationId,
            versionId,
            forwardNodeId
        });
        const result = await response.json();
        await refreshRoadmap('compensation');
        await openCompensationElement(result.elementType || 'task', result.elementId || '', '');
        notify('Compensation activated.', 'success');
    };

    const nodeFromAction = (root, target) => {
        const wrap = target.closest('.ko-roadmap-node-wrap');
        const element = wrap?.querySelector('[data-roadmap-node]');
        return element ? root.roadmapController?.nodes?.get(element.dataset.roadmapNode) : null;
    };

    const openForwardSchemaOwner = async (ownerId, stageId = '') => {
        if (ownerId.startsWith('trigger-'))
            return openForwardTriggerEditor(rawId(ownerId, 'trigger-'));

        const taskStageId = stageId || '';
        if (!taskStageId) throw new Error('The task stage could not be identified.');
        return openTaskEditor(rawId(ownerId, 'task-'), taskStageId);
    };

    const openForwardGate = async (node, requestedGate = '') => {
        const kind = nodeKind(node);
        const data = nodeData(node);
        let ownerId = nodeId(node);
        let gate = requestedGate;
        if (!gate && kind === 'condition') {
            if ((data['Condition kind'] || data.conditionKind) === 'Branch route') {
                const ownerStage = data['Owner stage'] || data.ownerStage;
                if (ownerStage) return openForwardStageEditor(rawId(ownerStage, 'stage-'));
                return;
            }
            gate = 'condition'; ownerId = data['Target node'] || data.targetNode || ownerId;
        } else if (!gate && kind === 'transformation') {
            gate = 'transformation'; ownerId = data['Target node'] || data.targetNode || ownerId;
        } else if (!gate && kind === 'validation') {
            ownerId = data['Target node'] || data.targetNode || ownerId;
            const phase = String(data['Validation phase'] || data.phase || data.Phase || '').toLowerCase();
            const engine = String(data.Engine || data.engine || '').toLowerCase();
            if (engine === 'schema') {
                return openForwardSchemaOwner(ownerId, rawId(value(node, 'ParentNodeId', ''), 'stage-'));
            }
            gate = ownerId.startsWith('trigger-') ? 'input-validation' : (phase === 'response' ? 'response-validation' : 'request-validation');
        }

        if (ownerId.startsWith('stage-') && gate === 'condition') {
            openButterMorph(`orchestration-stage-execution-condition:${versionId}:${rawId(ownerId, 'stage-')}`, 'validation', 'Stage execution condition');
            return;
        }
        if (ownerId.startsWith('task-')) {
            const taskId = rawId(ownerId, 'task-');
            const taskStageId = rawId(value(node, 'ParentNodeId', ''), 'stage-');
            if (['transformation', 'request-validation', 'response-validation'].includes(gate)) {
                const stageUrl = workspace.dataset.stagePageTemplate.replace('__stageId__', encodeURIComponent(taskStageId));
                const response = await fetch(`${handlerUrl(stageUrl, 'TaskForEdit')}&taskId=${encodeURIComponent(taskId)}`);
                if (!response.ok) throw new Error('The task payload contract could not be verified.');
                const payload = await response.json();
                const kind = String(value(payload, 'Kind', 'Messaging')).toLowerCase();
                const prefix = kind === 'http' ? 'Http' : 'Messaging';
                if (!String(value(payload, `${prefix}SchemaContractKey`, '')).trim()) {
                    notify('Bind a payload contract before configuring transformations or validations.', 'warning');
                    return openForwardSchemaOwner(ownerId, taskStageId);
                }
            }
            if (gate === 'condition') openButterMorph(`orchestration-task-execution-condition:${versionId}:${taskId}`, 'validation', 'Task execution condition');
            else if (gate === 'transformation') openButterMorph(`orchestration-task-transform:${versionId}:${taskId}`, 'mapping', 'Task request transformation');
            else if (gate === 'request-validation') openButterMorph(`orchestration-task-request-validation:${versionId}:${taskId}`, 'validation', 'Task request validation');
            else if (gate === 'response-validation') openButterMorph(`orchestration-task-response-validation:${versionId}:${taskId}`, 'validation', 'Backchannel result validation');
            else if (gate === 'schema-validation') return openForwardSchemaOwner(ownerId, rawId(value(node, 'ParentNodeId', ''), 'stage-'));
            return;
        }
        if (ownerId.startsWith('trigger-') && gate === 'input-validation') {
            const triggerId = rawId(ownerId, 'trigger-');
            const url = new URL(window.location.href);
            url.searchParams.set('handler', 'TriggerForEdit');
            url.searchParams.set('triggerId', triggerId);
            const response = await fetch(url);
            if (!response.ok) throw new Error('The trigger payload contract could not be verified.');
            const payload = await response.json();
            if (!String(value(payload, 'EventSchemaContractKey', '')).trim()) {
                notify('Bind a payload contract before configuring input validation.', 'warning');
                return openForwardSchemaOwner(ownerId);
            }
            openButterMorph(`orchestration-trigger-input-validation:${versionId}:${rawId(ownerId, 'trigger-')}`, 'validation', 'Trigger input validation');
        } else if (gate === 'schema-validation') {
            return openForwardSchemaOwner(ownerId, rawId(value(node, 'ParentNodeId', ''), 'stage-'));
        }
    };

    const openCompensationGate = async (node, requestedGate = '') => {
        const kind = nodeKind(node);
        const data = nodeData(node);
        let ownerId = nodeId(node);
        let gate = requestedGate;
        if (!gate && ['condition', 'transformation', 'validation'].includes(kind)) {
            ownerId = data['Target node'] || data.targetNode || ownerId;
            if (kind === 'condition') gate = 'condition';
            else if (kind === 'transformation') gate = 'transformation';
            else if (String(data.Engine || data.engine || '').toLowerCase() === 'schema') gate = 'schema-validation';
            else gate = String(data['Validation phase'] || data.phase || '').toLowerCase() === 'response' ? 'response-validation' : 'request-validation';
        }
        const ownerKind = ownerId.startsWith('stage-') ? 'stage' : 'task';
        const ownerRawId = rawId(ownerId, `${ownerKind}-`);
        const stageId = ownerKind === 'task' ? rawId(value(node, 'ParentNodeId', ''), 'stage-') : '';
        const url = new URL(workspace.dataset.compensationElementUrl, window.location.origin);
        url.searchParams.set('handler', 'CompensationElement');
        url.searchParams.set('orchestrationId', orchestrationId);
        url.searchParams.set('versionId', versionId);
        url.searchParams.set('elementType', ownerKind);
        url.searchParams.set('elementId', ownerRawId);
        if (stageId) url.searchParams.set('stageId', stageId);
        const response = await fetch(url);
        if (!response.ok) throw new Error('The compensation gate could not be loaded.');
        const payload = await response.json();
        if (ownerKind === 'task' && ['transformation', 'request-validation', 'response-validation'].includes(gate)) {
            const taskKind = String(value(payload, 'taskKind', 'Messaging')).toLowerCase();
            const prefix = taskKind === 'http' ? 'http' : 'messaging';
            if (!String(value(payload, `${prefix}SchemaContractKey`, '')).trim()) {
                notify('Bind a payload contract before configuring transformations or validations.', 'warning');
                return openCompensationElement('task', ownerRawId, stageId);
            }
        }
        if (gate === 'schema-validation') {
            if (ownerKind !== 'task') throw new Error('Schema validation is available on compensation tasks.');
            return openCompensationElement('task', ownerRawId, stageId);
        }
        if (ownerKind === 'stage' && gate === 'condition') {
            openButterMorph(`orchestration-compensation-stage-execution-condition:${versionId}:${ownerRawId}`, 'validation', 'Compensation stage condition');
            return;
        }
        if (ownerKind !== 'task') return;
        if (gate === 'condition')
            openButterMorph(`orchestration-compensation-task-execution-condition:${versionId}:${ownerRawId}`, 'validation', 'Compensation task condition');
        else if (gate === 'transformation')
            openButterMorph(`orchestration-compensation-task-transform:${versionId}:${ownerRawId}`, 'mapping', 'Compensation request transformation');
        else if (gate === 'request-validation')
            openButterMorph(`orchestration-compensation-task-request-validation:${versionId}:${ownerRawId}`, 'validation', 'Compensation request validation');
        else if (gate === 'response-validation')
            openButterMorph(`orchestration-compensation-task-response-validation:${versionId}:${ownerRawId}`, 'validation', 'Compensation result validation');
    };

    const openGate = (root, node, gate = '') => currentView(root) === 'compensation'
        ? openCompensationGate(node, gate)
        : openForwardGate(node, gate);

    const deleteRoadmapElement = async (root, node) => {
        const view = currentView(root);
        const kind = nodeKind(node);
        const id = nodeId(node);
        const data = nodeData(node);
        const label = value(node, 'Title', '') || kind;
        if (!await confirmAction(`Delete ${label}?`, 'This removes the selected roadmap element and cannot be undone.')) return;
        if (['condition', 'transformation', 'validation'].includes(kind)) {
            if ((data['Condition kind'] || data.conditionKind) === 'Branch route') {
                if (view === 'compensation') await postJson(workspace.dataset.deleteCompensationElementUrl, { orchestrationId, versionId, elementType: 'branch', elementId: rawId(id, 'condition-') });
                else await postJson(workspace.dataset.deleteStageRouteUrl, { routeId: rawId(id, 'condition-') });
            } else {
                await postJson(workspace.dataset.deleteGateUrl, {
                    orchestrationId, versionId, view, gateType: kind,
                    gateId: id, ownerId: data['Owner parallel group']
                        ? `parallel-group-${data['Owner parallel group']}`
                        : (data['Target node'] || data.targetNode || ''),
                    stageId: rawId(value(node, 'ParentNodeId', ''), 'stage-'),
                    phase: data['Validation phase'] || data.phase || data.Phase || ''
                });
            }
            showViewAfterReload(view);
            return;
        }
        if (view === 'compensation') {
            await postJson(workspace.dataset.deleteCompensationElementUrl, { orchestrationId, versionId, elementType: kind, elementId: rawId(id, `${kind}-`) });
        } else if (kind === 'stage') {
            await postForm(workspace.dataset.deleteStageUrl, { orchestrationId, versionId, stageId: rawId(id, 'stage-') });
        } else if (kind === 'trigger') {
            await postForm(workspace.dataset.deleteTriggerUrl, { orchestrationId, versionId, triggerId: rawId(id, 'trigger-') });
        } else if (kind === 'task') {
            const stageId = rawId(value(node, 'ParentNodeId', ''), 'stage-');
            await postForm(handlerUrl(roadmapElementUrl('task', stageId), 'DeleteTask'), { orchestrationId, versionId, stageId, taskId: rawId(id, 'task-') }, true);
        }
        showViewAfterReload(view);
    };

    const roadmapPackageIdentity = node => {
        const kind = nodeKind(node);
        const id = rawId(nodeId(node), `${kind}-`);
        const stageId = kind === 'task' ? rawId(value(node, 'ParentNodeId', ''), 'stage-') : '';
        return { kind, id, stageId };
    };
    const copyRoadmapElement = async node => {
        const { kind, id, stageId } = roadmapPackageIdentity(node);
        await writeClipboard(await loadRoadmapPackage(kind, id, stageId), kind);
    };
    const exportRoadmapElement = async node => {
        const { kind, id, stageId } = roadmapPackageIdentity(node);
        exportPackage(await loadRoadmapPackage(kind, id, stageId), kind);
    };

    let contextMenu = null;
    let contextMenuKey = '';
    const closeContextMenu = () => { contextMenu?.remove(); contextMenu = null; contextMenuKey = ''; };
    const openContextMenu = (root, node, clientX, clientY) => {
        const requestedKey = `${currentView(root)}:${nodeId(node)}`;
        if (contextMenu && contextMenuKey === requestedKey) {
            closeContextMenu();
            return;
        }
        closeContextMenu();
        const kind = nodeKind(node);
        if (!['trigger', 'stage', 'task'].includes(kind)) return;
        const menu = el('div', 'ko-roadmap-context-menu');
        menu.setAttribute('role', 'menu');
        const item = (icon, text, action, danger = false) => {
            const button = el('button', danger ? 'is-danger' : ''); button.type = 'button';
            button.innerHTML = `<i class="bi ${icon}" aria-hidden="true"></i><span>${text}</span>`;
            button.addEventListener('click', async () => { closeContextMenu(); await action(); });
            menu.append(button);
        };
        item('bi-clipboard', `Copy ${kind}`, () => copyRoadmapElement(node));
        item('bi-download', `Export ${kind}`, () => exportRoadmapElement(node));
        if (canEdit) item('bi-trash3', `Delete ${kind}`, () => deleteRoadmapElement(root, node), true);
        document.body.append(menu);
        const rect = menu.getBoundingClientRect();
        menu.style.left = `${Math.max(8, Math.min(clientX, window.innerWidth - rect.width - 8))}px`;
        menu.style.top = `${Math.max(8, Math.min(clientY, window.innerHeight - rect.height - 8))}px`;
        contextMenu = menu;
        contextMenuKey = requestedKey;
        menu.querySelector('button')?.focus();
    };
    document.addEventListener('pointerdown', event => {
        if (contextMenu && !contextMenu.contains(event.target) && !event.target.closest?.('[data-roadmap-context-menu]')) closeContextMenu();
    });
    document.addEventListener('keydown', event => { if (event.key === 'Escape') closeContextMenu(); });
    let insertMenu = null;
    let insertMenuAnchor = null;
    const closeInsertMenu = () => { insertMenu?.remove(); insertMenu = null; insertMenuAnchor = null; };
    const stageFlowBlocks = (root, stageNodeId) => {
        const blocks = [];
        root.querySelectorAll(`[data-roadmap-node][data-roadmap-parent="${CSS.escape(stageNodeId)}"]`).forEach(element => {
            if (element.dataset.roadmapKind !== 'task' || element.dataset.roadmapGroup) return;
            blocks.push({ id: element.dataset.roadmapNode, type: 'task', x: element.parentElement?.offsetLeft || 0 });
        });
        root.querySelectorAll(`[data-roadmap-parallel-group][data-roadmap-stage="${CSS.escape(stageNodeId)}"]`).forEach(element => {
            blocks.push({ id: `parallel-group-${element.dataset.roadmapParallelGroup}`, type: 'parallelGroup', x: element.offsetLeft || 0 });
        });
        return blocks.sort((a, b) => a.x - b.x);
    };
    const insertionContext = (root, anchor) => {
        const scope = anchor.dataset.roadmapScope || 'stage-flow';
        const stageNodeId = anchor.dataset.roadmapStage || '';
        const stageId = rawId(stageNodeId, 'stage-');
        const groupId = anchor.dataset.roadmapGroup || '';
        let afterNodeId = anchor.dataset.roadmapAfterNode ||
            (anchor.dataset.roadmapAfterGroup ? `parallel-group-${anchor.dataset.roadmapAfterGroup}` : '');
        let targetNodeId = anchor.dataset.roadmapBeforeNode || '';
        if (groupId && targetNodeId) {
            const groupTasks = orderedNodes(root, 'task', stageNodeId)
                .filter(node => String(nodeData(node)['Parallel group'] || '') === groupId);
            const targetIndex = groupTasks.findIndex(node => nodeId(node) === targetNodeId);
            afterNodeId = targetIndex > 0 ? nodeId(groupTasks[targetIndex - 1]) : '';
        } else if (anchor.dataset.roadmapBeforeGroup) {
            targetNodeId = `parallel-group-${anchor.dataset.roadmapBeforeGroup}`;
            const blocks = stageFlowBlocks(root, stageNodeId);
            const targetIndex = blocks.findIndex(block => block.id === targetNodeId);
            afterNodeId = targetIndex > 0 ? blocks[targetIndex - 1].id : '';
        }
        if (!targetNodeId && afterNodeId && !groupId) {
            const blocks = stageFlowBlocks(root, stageNodeId);
            const index = blocks.findIndex(block => block.id === afterNodeId);
            targetNodeId = index >= 0 ? blocks[index + 1]?.id || '' : '';
        }
        if (!targetNodeId && afterNodeId && groupId) {
            const tasks = orderedNodes(root, 'task', stageNodeId)
                .filter(node => String(nodeData(node)['Parallel group'] || '') === groupId);
            const index = tasks.findIndex(node => nodeId(node) === afterNodeId);
            targetNodeId = index >= 0 ? nodeId(tasks[index + 1]) : '';
        }
        return { scope, stageId, stageNodeId, groupId, afterNodeId, targetNodeId };
    };
    const insertRelative = (items, item, beforeId = '', afterId = '', idSelector = value => value.id) => {
        const beforeIndex = beforeId ? items.findIndex(candidate => idSelector(candidate) === beforeId) : -1;
        const afterIndex = afterId ? items.findIndex(candidate => idSelector(candidate) === afterId) : -1;
        const index = beforeIndex >= 0 ? beforeIndex : afterIndex >= 0 ? afterIndex + 1 : items.length;
        items.splice(index, 0, item);
    };
    const placePastedRoadmapElement = async (root, placement, elementType, elementId) => {
        if (elementType === 'trigger') return;
        if (elementType === 'stage') {
            const stageIds = orderedNodes(root, 'stage').map(node => rawId(nodeId(node), 'stage-'));
            insertRelative(
                stageIds,
                elementId,
                rawId(placement.beforeStageId || '', 'stage-'),
                rawId(placement.afterStageId || '', 'stage-'),
                value => value);
            await postJson(workspace.dataset.reorderStagesUrl, { versionId, stageIds });
            return;
        }
        if (!['task', 'parallelGroup'].includes(elementType) || !placement.stageId) return;

        const stageNodeId = `stage-${placement.stageId}`;
        const taskNodes = orderedNodes(root, 'task', stageNodeId);
        const taskItems = taskNodes.map(node => {
            const data = nodeData(node);
            return {
                taskId: rawId(nodeId(node), 'task-'),
                parallelGroupId: data['Parallel group'] === 'None' ? '' : String(data['Parallel group'] || '')
            };
        });
        const taskById = new Map(taskItems.map(item => [item.taskId, item]));
        const blocks = stageFlowBlocks(root, stageNodeId).map(block => {
            if (block.type === 'task') {
                const task = taskById.get(rawId(block.id, 'task-'));
                return { ...block, items: task ? [task] : [] };
            }
            const groupId = rawId(block.id, 'parallel-group-');
            return { ...block, groupId, items: taskItems.filter(item => item.parallelGroupId === groupId) };
        });

        if (elementType === 'parallelGroup') {
            insertRelative(blocks, {
                id: `parallel-group-${elementId}`,
                type: 'parallelGroup',
                groupId: elementId,
                items: []
            }, placement.targetNodeId, placement.afterNodeId);
        } else if (placement.groupId) {
            const group = blocks.find(block => block.groupId === placement.groupId);
            if (!group) throw new Error('The target parallel group is no longer available.');
            insertRelative(
                group.items,
                { taskId: elementId, parallelGroupId: placement.groupId },
                rawId(placement.targetNodeId || '', 'task-'),
                rawId(placement.afterNodeId || '', 'task-'),
                item => item.taskId);
        } else {
            insertRelative(blocks, {
                id: `task-${elementId}`,
                type: 'task',
                items: [{ taskId: elementId, parallelGroupId: '' }]
            }, placement.targetNodeId, placement.afterNodeId);
        }

        const items = blocks.flatMap(block => block.items);
        const groups = blocks
            .map((block, order) => block.groupId ? { groupId: block.groupId, order } : null)
            .filter(Boolean);
        const stageUrl = workspace.dataset.stagePageTemplate.replace('__stageId__', encodeURIComponent(placement.stageId));
        await postJson(handlerUrl(stageUrl, 'ReorderTasks'), { stageId: placement.stageId, items, groups });
    };
    const openInsertMenu = (root, anchor) => {
        if (insertMenu && insertMenuAnchor === anchor) { closeInsertMenu(); return; }
        closeInsertMenu();
        const view = currentView(root);
        const context = insertionContext(root, anchor);
        const { scope, stageId, groupId: parallelGroupId, afterNodeId, targetNodeId } = context;
        const menu = el('div', 'ko-roadmap-insert-menu');
        menu.setAttribute('role', 'menu');
        const action = (icon, label, callback, title = label) => {
            const button = el('button'); button.type = 'button';
            button.innerHTML = `<i class="bi ${icon}" aria-hidden="true"></i><span>${label}</span>`;
            button.title = title; button.setAttribute('aria-label', title);
            button.addEventListener('click', async () => { closeInsertMenu(); await callback(); });
            menu.append(button);
        };
        if (scope === 'triggers') {
            action('bi-lightning-charge-fill', 'Trigger', createTriggerAndEdit, 'Add trigger');
        } else if (scope === 'stages') {
            action('bi-layers-fill', 'Stage', () => createStageAndEdit(
                view,
                root,
                anchor.dataset.roadmapAfterStage || '',
                anchor.dataset.roadmapBeforeStage || ''), 'Add stage');
            const stages = orderedNodes(root, 'stage');
            const afterStageId = anchor.dataset.roadmapAfterStage || '';
            const beforeStageId = anchor.dataset.roadmapBeforeStage || '';
            const index = stages.findIndex(node => nodeId(node) === afterStageId);
            const nextStage = beforeStageId
                ? stages.find(node => nodeId(node) === beforeStageId)
                : index >= 0 ? stages[index + 1] : null;
            if (nextStage) action('bi-signpost-split', 'Condition', () => openGate(root, nextStage, 'condition'), 'Execution condition for the following stage');
        } else {
            action('bi-check2-square', 'Task',
                () => createTaskAndEdit(view, stageId, root, afterNodeId, parallelGroupId, targetNodeId), 'Add task');
            if (!parallelGroupId) {
                action('bi-distribute-horizontal', 'Parallel',
                    () => createParallelGroupAndEdit(view, stageId, root, afterNodeId, targetNodeId), 'Add parallel group');
            }
            if (targetNodeId?.startsWith('task-')) {
                const target = root.roadmapController?.nodes?.get(targetNodeId);
                if (target) {
                    action('bi-signpost-split', 'Condition', () => openGate(root, target, 'condition'), 'Execution condition for the following task');
                    action('bi-bezier2', 'Transform', () => openGate(root, target, 'transformation'), 'Transformation for the following task');
                }
            } else if (targetNodeId?.startsWith('parallel-group-')) {
                const targetGroup = rawId(targetNodeId, 'parallel-group-');
                action('bi-signpost-split', 'Condition', () => openButterMorph(
                    `${view === 'compensation' ? 'orchestration-compensation-parallel-group-execution-condition' : 'orchestration-parallel-group-execution-condition'}:${versionId}:${targetGroup}`,
                    'validation', 'Parallel group execution condition'), 'Execution condition for the following group');
            }
        }
        if (view === 'forward') {
            const more = el('button', 'is-more'); more.type = 'button';
            more.innerHTML = '<i class="bi bi-three-dots" aria-hidden="true"></i><span>More</span>';
            more.title = 'Duplicate, paste or import'; more.setAttribute('aria-label', more.title);
            more.addEventListener('click', event => {
                event.stopPropagation();
                const submenu = el('div', 'ko-roadmap-insert-submenu');
                const placement = {
                    root,
                    ...context,
                    afterStageId: anchor.dataset.roadmapAfterStage || '',
                    beforeStageId: anchor.dataset.roadmapBeforeStage || ''
                };
                const addMore = (icon, text, callback) => {
                    const button = el('button'); button.type = 'button';
                    button.innerHTML = `<i class="bi ${icon}" aria-hidden="true"></i><span>${text}</span>`;
                    button.addEventListener('click', async () => { closeInsertMenu(); await callback(); });
                    submenu.append(button);
                };
                const priorStageId = rawId(anchor.dataset.roadmapAfterStage || '', 'stage-');
                const previousReference = scope === 'stages' && priorStageId
                    ? { type: 'stage', id: priorStageId }
                    : afterNodeId ? {
                        type: afterNodeId.startsWith('parallel-group-') ? 'parallelGroup' : 'task',
                        id: rawId(afterNodeId, afterNodeId.startsWith('parallel-group-') ? 'parallel-group-' : 'task-')
                    } : null;
                if (previousReference) {
                    addMore('bi-copy', 'Duplicate previous', async () => pasteRoadmapPackage(
                        await loadRoadmapPackage(previousReference.type, previousReference.id, stageId),
                        previousReference.type,
                        stageId,
                        placement));
                }
                addMore('bi-clipboard-plus', 'Paste', async () => {
                    const text = await readClipboard();
                    const parsed = JSON.parse(text);
                    const allowed = scope === 'stage-flow'
                        ? ['task', 'parallelGroup']
                        : scope === 'parallel-group' ? ['task']
                            : scope === 'triggers' ? ['trigger'] : ['stage'];
                    if (!allowed.includes(parsed.elementType)) throw new Error(`This insertion point does not accept a ${parsed.elementType}.`);
                    await pasteRoadmapPackage(text, parsed.elementType, stageId, placement);
                });
                addMore('bi-file-earmark-arrow-up', 'Import', () => importRoadmapPackage(
                    scope === 'triggers' ? 'trigger' : scope === 'stages' ? 'stage' : '', stageId, placement));
                menu.querySelector('.ko-roadmap-insert-submenu')?.remove();
                menu.append(submenu);
            });
            menu.append(more);
        }
        document.body.append(menu);
        const anchorBounds = anchor.getBoundingClientRect();
        const menuBounds = menu.getBoundingClientRect();
        menu.style.left = `${Math.max(8, Math.min(anchorBounds.left, window.innerWidth - menuBounds.width - 8))}px`;
        menu.style.top = `${Math.max(8, Math.min(anchorBounds.bottom + 6, window.innerHeight - menuBounds.height - 8))}px`;
        insertMenu = menu;
        insertMenuAnchor = anchor;
        menu.querySelector('button')?.focus();
    };
    document.addEventListener('pointerdown', event => {
        if (insertMenu && !insertMenu.contains(event.target) && !event.target.closest?.('[data-roadmap-insert]')) closeInsertMenu();
    });
    document.addEventListener('keydown', event => { if (event.key === 'Escape') closeInsertMenu(); });

    const deleteParallelGroup = async (root, groupElement) => {
        const view = currentView(root);
        const stageId = rawId(groupElement.dataset.roadmapStage, 'stage-');
        const groupId = groupElement.dataset.roadmapParallelGroup;
        if (!await confirmAction('Remove parallel group?', 'Its tasks will remain in the stage as sequential tasks.', 'Remove group')) return;
        if (view === 'compensation') {
            await postJson(workspace.dataset.deleteCompensationElementUrl, {
                orchestrationId, versionId, elementType: 'parallelGroup', elementId: groupId
            });
        } else {
            const stageUrl = workspace.dataset.stagePageTemplate.replace('__stageId__', encodeURIComponent(stageId));
            await postJson(handlerUrl(stageUrl, 'DeleteParallelGroup'), { stageId, groupId });
        }
        await refreshRoadmap(view);
        notify('Parallel group removed; its tasks were preserved.', 'success');
    };
    const openParallelGroupMenu = (root, groupElement, clientX, clientY) => {
        const view = currentView(root);
        const groupId = groupElement.dataset.roadmapParallelGroup;
        const stageId = rawId(groupElement.dataset.roadmapStage, 'stage-');
        const requestedKey = `${view}:parallelGroup:${groupId}`;
        if (contextMenu && contextMenuKey === requestedKey) { closeContextMenu(); return; }
        closeContextMenu();
        const menu = el('div', 'ko-roadmap-context-menu'); menu.setAttribute('role', 'menu');
        const add = (icon, text, action, danger = false) => {
            const button = el('button', danger ? 'is-danger' : ''); button.type = 'button';
            button.innerHTML = `<i class="bi ${icon}" aria-hidden="true"></i><span>${text}</span>`;
            button.addEventListener('click', async () => { closeContextMenu(); await action(); });
            menu.append(button);
        };
        if (view === 'forward') {
            add('bi-clipboard', 'Copy parallel group', async () => writeClipboard(await loadRoadmapPackage('parallelGroup', groupId, stageId), 'parallel group'));
            add('bi-download', 'Export parallel group', async () => exportPackage(await loadRoadmapPackage('parallelGroup', groupId, stageId), 'parallel group'));
        }
        add('bi-trash3', 'Delete parallel group', () => deleteParallelGroup(root, groupElement), true);
        document.body.append(menu);
        const rect = menu.getBoundingClientRect();
        menu.style.left = `${Math.max(8, Math.min(clientX, window.innerWidth - rect.width - 8))}px`;
        menu.style.top = `${Math.max(8, Math.min(clientY, window.innerHeight - rect.height - 8))}px`;
        contextMenu = menu; contextMenuKey = requestedKey;
        menu.querySelector('button')?.focus();
    };
    const openParallelGroupCondition = (root, groupElement) => openButterMorph(
        `${currentView(root) === 'compensation' ? 'orchestration-compensation-parallel-group-execution-condition' : 'orchestration-parallel-group-execution-condition'}:${versionId}:${groupElement.dataset.roadmapParallelGroup}`,
        'validation', 'Parallel group execution condition');

    const bindRoadmapRoot = root => {
        if (!root || root.dataset.designerBound === 'true') return;
        root.dataset.designerBound = 'true';
        root.addEventListener('roadmap:edit-node', event => editNode(root, event.detail.node));
        root.addEventListener('click', async event => {
            const insertButton = event.target.closest('[data-roadmap-insert]');
            const groupConditionButton = event.target.closest('[data-roadmap-group-condition]');
            const copyGroupButton = event.target.closest('[data-roadmap-copy-group]');
            const exportGroupButton = event.target.closest('[data-roadmap-export-group]');
            const deleteGroupButton = event.target.closest('[data-roadmap-delete-group]');
            const gateButton = event.target.closest('[data-roadmap-gate-action]');
            const addCompensationButton = event.target.closest('[data-roadmap-add-compensation]');
            const copyButton = event.target.closest('[data-roadmap-copy-node]');
            const exportButton = event.target.closest('[data-roadmap-export-node]');
            const deleteButton = event.target.closest('[data-roadmap-delete-node]');
            if (!insertButton && !groupConditionButton && !copyGroupButton && !exportGroupButton && !deleteGroupButton &&
                !gateButton && !addCompensationButton && !copyButton && !exportButton && !deleteButton) return;
            event.preventDefault();
            event.stopImmediatePropagation();
            if (insertButton) {
                openInsertMenu(root, insertButton);
                return;
            }
            if (groupConditionButton || copyGroupButton || exportGroupButton || deleteGroupButton) {
                const groupAction = groupConditionButton || copyGroupButton || exportGroupButton || deleteGroupButton;
                const group = groupAction.closest('[data-roadmap-parallel-group]');
                try {
                    if (groupConditionButton) openParallelGroupCondition(root, group);
                    else {
                        const groupId = group.dataset.roadmapParallelGroup;
                        const stageId = rawId(group.dataset.roadmapStage, 'stage-');
                        if (copyGroupButton)
                            await writeClipboard(await loadRoadmapPackage('parallelGroup', groupId, stageId), 'parallel group');
                        else if (exportGroupButton)
                            exportPackage(await loadRoadmapPackage('parallelGroup', groupId, stageId), 'parallel group');
                        else await deleteParallelGroup(root, group);
                    }
                }
                catch (error) { notify(error.message || 'The parallel group action could not be completed.', 'danger'); }
                return;
            }
            const node = nodeFromAction(root, event.target);
            if (!node) return;
            try {
                if (gateButton) await openGate(root, node, gateButton.dataset.roadmapGateAction);
                else if (addCompensationButton) await activateCompensation(root, node);
                else if (copyButton) await copyRoadmapElement(node);
                else if (exportButton) await exportRoadmapElement(node);
                else if (deleteButton) await deleteRoadmapElement(root, node);
            } catch (error) { notify(error.message || 'The roadmap action could not be completed.', 'danger'); }
        }, true);
        root.addEventListener('contextmenu', event => {
            if (!canEdit) return;
            const element = event.target.closest('[data-roadmap-node]');
            if (!element) return;
            const node = root.roadmapController?.nodes?.get(element.dataset.roadmapNode);
            if (!node || !['trigger', 'stage', 'task'].includes(nodeKind(node))) return;
            event.preventDefault();
            openContextMenu(root, node, event.clientX, event.clientY);
        });
        root.addEventListener('click', event => {
            const parallelGroup = event.target.closest('[data-roadmap-parallel-group]');
            if (canEdit && parallelGroup && root.dataset.roadmapSuppressClick !== 'true' &&
                !event.target.closest('button, a, input, select, textarea')) {
                event.preventDefault();
                event.stopImmediatePropagation();
                openParallelGroupEditor(currentView(root), rawId(parallelGroup.dataset.roadmapStage, 'stage-'), parallelGroup.dataset.roadmapParallelGroup)
                    .catch(error => notify(error.message || 'The parallel group could not be opened.', 'danger'));
                return;
            }
            const button = event.target.closest('[data-roadmap-node]');
            if (!canEdit || !button || root.dataset.roadmapSuppressClick === 'true') return;
            event.preventDefault();
            event.stopImmediatePropagation();
            const node = root.roadmapController?.nodes?.get(button.dataset.roadmapNode);
            if (node) editNode(root, node);
        }, true);
        root.addEventListener('keydown', event => {
            if (!canEdit || (event.key !== 'Enter' && event.key !== ' ')) return;
            const parallelGroup = event.target.closest('[data-roadmap-parallel-group]');
            if (parallelGroup) {
                event.preventDefault();
                openParallelGroupEditor(currentView(root), rawId(parallelGroup.dataset.roadmapStage, 'stage-'), parallelGroup.dataset.roadmapParallelGroup)
                    .catch(error => notify(error.message || 'The parallel group could not be opened.', 'danger'));
                return;
            }
            const button = event.target.closest('[data-roadmap-node]');
            if (!button) return;
            event.preventDefault();
            event.stopImmediatePropagation();
            const node = root.roadmapController?.nodes?.get(button.dataset.roadmapNode);
            if (node) editNode(root, node);
        }, true);
        root.addEventListener('roadmap:move-node', event => moveNode(root, event.detail));
    };
    const bindDesignerRoadmaps = scope => {
        if (scope?.matches?.('[data-orchestration-roadmap]')) bindRoadmapRoot(scope);
        scope?.querySelectorAll?.('[data-orchestration-roadmap]').forEach(bindRoadmapRoot);
    };

    const orderedNodes = (root, kind, parentId = null) => [...(root.roadmapController?.nodes?.values() || [])]
        .filter(node => nodeKind(node) === kind && (parentId === null || value(node, 'ParentNodeId', '') === parentId));
    const forwardAnchor = (node, prefix) => {
        const data = nodeData(node);
        const forwardNode = String(data['Forward node'] || data.forwardNode || '');
        return forwardNode.startsWith(prefix) ? rawId(forwardNode, prefix) : '';
    };
    const backboneState = node => String(nodeData(node).Backbone || nodeData(node).backbone || '').toLowerCase();
    const isProjectedBackbone = node => backboneState(node) === 'projected';
    const isFixedBackbone = node => !!backboneState(node);
    const nextForwardAnchor = (root, kind, parentId, afterNodeId, prefix) => {
        const candidates = orderedNodes(root, kind, parentId);
        let start = 0;
        if (afterNodeId) {
            const rawAfter = rawId(afterNodeId, `${kind}-`);
            const direct = candidates.findIndex(node => nodeId(node) === afterNodeId ||
                rawId(nodeId(node), `${kind}-`) === rawAfter);
            if (direct >= 0) start = direct + 1;
            else if (afterNodeId.startsWith('parallel-group-')) {
                const groupId = rawId(afterNodeId, 'parallel-group-');
                const grouped = candidates.map((node, index) =>
                    String(nodeData(node)['Parallel group'] || '') === groupId ? index : -1).filter(index => index >= 0);
                if (grouped.length > 0) start = grouped[grouped.length - 1] + 1;
            }
        }
        for (let index = start; index < candidates.length; index++) {
            const anchor = forwardAnchor(candidates[index], prefix);
            if (anchor) return anchor;
        }
        return '';
    };
    const moveInArray = (items, source, target, before) => {
        const sourceIndex = items.indexOf(source);
        if (sourceIndex >= 0) items.splice(sourceIndex, 1);
        const targetIndex = items.indexOf(target);
        items.splice(targetIndex < 0 ? items.length : targetIndex + (before ? 0 : 1), 0, source);
    };
    async function moveNode(root, detail) {
        if (!canEdit) return;
        const view = currentView(root);
        try {
            if (detail.kind === 'stage') {
                const stages = orderedNodes(root, 'stage');
                const source = root.roadmapController.nodes.get(detail.nodeId);
                const targetId = detail.targetKind === 'stage' ? detail.targetNodeId : detail.targetParentId;
                const target = root.roadmapController.nodes.get(targetId);
                if (!source || !target || source === target) return;
                if (view === 'compensation' && isFixedBackbone(source)) {
                    notify('The inverse-backbone order follows the Forward roadmap. Add an independent recovery stage between its anchors.', 'warning');
                    return;
                }
                const compensationItems = list => list.filter(node => !isProjectedBackbone(node)).map((node, index, persisted) => {
                    const independent = !isFixedBackbone(node);
                    const visibleIndex = list.indexOf(node);
                    const nextAnchor = independent
                        ? list.slice(visibleIndex + 1).map(candidate => forwardAnchor(candidate, 'stage-')).find(Boolean) || ''
                        : '';
                    return { stageId: rawId(nodeId(node), 'stage-'), insertBeforeForwardStageId: nextAnchor };
                });
                const beforeItems = compensationItems(stages);
                const beforeIds = stages.map(node => rawId(nodeId(node), 'stage-'));
                moveInArray(stages, source, target, detail.before);
                const afterItems = compensationItems(stages);
                const afterIds = stages.map(node => rawId(nodeId(node), 'stage-'));
                const applyOrder = items => view === 'compensation'
                    ? postJson(workspace.dataset.reorderCompensationStagesUrl, { orchestrationId, versionId, items })
                    : postJson(workspace.dataset.reorderStagesUrl, { versionId, stageIds: items });
                await applyOrder(view === 'compensation' ? afterItems : afterIds);
                remember({
                    label: 'stage reorder',
                    undo: async () => { await applyOrder(view === 'compensation' ? beforeItems : beforeIds); await refreshRoadmap(view); },
                    redo: async () => { await applyOrder(view === 'compensation' ? afterItems : afterIds); await refreshRoadmap(view); }
                });
                await refreshRoadmap(view);
                return;
            }
            if (!['task', 'parallelgroup'].includes(detail.kind)) return;
            const sourceStageNodeId = detail.parentId;
            const targetStageNodeId = detail.targetKind === 'stage' ? detail.targetNodeId : detail.targetParentId;
            if (sourceStageNodeId && targetStageNodeId && sourceStageNodeId !== targetStageNodeId) {
                notify('Tasks and parallel groups stay inside their owning stage. Create or paste the item in the target stage.', 'warning');
                return;
            }
            const stageNodeId = detail.parentId || detail.targetParentId;
            const stageId = rawId(stageNodeId, 'stage-');
            if (!stageId) return;
            const taskNodes = orderedNodes(root, 'task', `stage-${stageId}`)
                .filter(task => view !== 'compensation' || !isProjectedBackbone(task));
            const sourceNode = root.roadmapController.nodes.get(detail.nodeId);
            if (view === 'compensation' && detail.kind === 'task' && isFixedBackbone(sourceNode)) {
                notify('A forward-linked recovery task is fixed to the inverse backbone. Add an independent task around it instead.', 'warning');
                return;
            }
            const beforeItems = taskNodes.map(task => {
                const data = nodeData(task);
                return {
                    taskId: rawId(nodeId(task), 'task-'),
                    parallelGroupId: data['Parallel group'] === 'None' ? '' : (data['Parallel group'] || ''),
                    insertBeforeForwardTaskId: ''
                };
            });
            const taskNodeById = new Map(taskNodes.map(node => [rawId(nodeId(node), 'task-'), node]));
            const assignCompensationTaskAnchors = items => {
                if (view !== 'compensation') return;
                items.forEach((item, index) => {
                    const node = taskNodeById.get(item.taskId);
                    item.insertBeforeForwardTaskId = node && isFixedBackbone(node)
                        ? ''
                        : items.slice(index + 1)
                            .map(candidate => taskNodeById.get(candidate.taskId))
                            .map(candidate => candidate ? forwardAnchor(candidate, 'task-') : '')
                            .find(Boolean) || '';
                });
            };
            assignCompensationTaskAnchors(beforeItems);
            const afterItems = beforeItems.map(item => ({ ...item }));
            const applyOrder = (items, groups = []) => view === 'compensation'
                ? postJson(workspace.dataset.reorderCompensationTasksUrl, { orchestrationId, versionId, stageId, items, groups })
                : postJson(handlerUrl(workspace.dataset.stagePageTemplate.replace('__stageId__', encodeURIComponent(stageId)), 'ReorderTasks'), { stageId, items, groups });
            const stageGroupElements = [...root.querySelectorAll('[data-roadmap-parallel-group]')]
                .filter(element => rawId(element.dataset.roadmapStage || '', 'stage-') === stageId &&
                    !String(element.dataset.roadmapParallelGroup || '').startsWith('backbone-'));
            const buildBlocks = items => {
                const blocks = [];
                const consumed = new Set();
                items.forEach(item => {
                    if (!item.parallelGroupId) {
                        blocks.push({ key: `task:${item.taskId}`, items: [item], x: root.querySelector(`[data-roadmap-node="task-${CSS.escape(item.taskId)}"]`)?.getBoundingClientRect().left ?? Number.MAX_SAFE_INTEGER });
                        return;
                    }
                    if (consumed.has(item.parallelGroupId)) return;
                    consumed.add(item.parallelGroupId);
                    const element = stageGroupElements.find(candidate => candidate.dataset.roadmapParallelGroup === item.parallelGroupId);
                    blocks.push({ key: `group:${item.parallelGroupId}`, groupId: item.parallelGroupId,
                        items: items.filter(candidate => candidate.parallelGroupId === item.parallelGroupId),
                        x: element?.getBoundingClientRect().left ?? Number.MAX_SAFE_INTEGER });
                });
                stageGroupElements.forEach(element => {
                    const groupId = element.dataset.roadmapParallelGroup || '';
                    if (!groupId || consumed.has(groupId)) return;
                    blocks.push({ key: `group:${groupId}`, groupId, items: [], x: element.getBoundingClientRect().left });
                });
                return blocks.sort((left, right) => left.x - right.x);
            };
            const groupPlacements = blocks => blocks.filter(block => block.groupId).map(block => {
                const blockIndex = blocks.indexOf(block);
                let insertBeforeForwardTaskId = '';
                if (view === 'compensation') {
                    for (const candidate of blocks.slice(blockIndex + 1)) {
                        insertBeforeForwardTaskId = candidate.items
                            .map(item => taskNodeById.get(item.taskId))
                            .map(node => node ? forwardAnchor(node, 'task-') : '')
                            .find(Boolean) || '';
                        if (insertBeforeForwardTaskId) break;
                    }
                }
                return { groupId: block.groupId, order: blockIndex, insertBeforeForwardTaskId };
            });
            const initialBlocks = buildBlocks(beforeItems);
            const beforeGroups = groupPlacements(initialBlocks);
            let afterGroups = beforeGroups.map(item => ({ ...item }));

            if (detail.kind === 'parallelgroup') {
                const blocks = buildBlocks(afterItems);
                const sourceBlock = blocks.find(block => block.key === `group:${detail.groupId || detail.nodeId}`);
                const targetKey = detail.targetKind === 'parallelgroup'
                    ? `group:${detail.targetGroupId || detail.targetNodeId}`
                    : detail.targetKind === 'task' ? `task:${rawId(detail.targetNodeId, 'task-')}` : '';
                let targetBlock = blocks.find(block => block.key === targetKey);
                if (detail.targetKind === 'task' && !targetBlock) {
                    const targetItem = afterItems.find(item => item.taskId === rawId(detail.targetNodeId, 'task-'));
                    if (targetItem?.parallelGroupId) targetBlock = blocks.find(block => block.key === `group:${targetItem.parallelGroupId}`);
                }
                if (!sourceBlock || !targetBlock || sourceBlock === targetBlock) return;
                moveInArray(blocks, sourceBlock, targetBlock, detail.before);
                afterItems.splice(0, afterItems.length, ...blocks.flatMap(block => block.items));
                afterGroups = groupPlacements(blocks);
            } else {
                const sourceId = rawId(detail.nodeId, 'task-');
                const sourceIndex = afterItems.findIndex(item => item.taskId === sourceId);
                if (sourceIndex < 0) return;
                const [sourceItem] = afterItems.splice(sourceIndex, 1);
                let targetGroup = '';
                let targetIndex = afterItems.length;
                if (detail.targetKind === 'parallelgroup') {
                    const targetParallelGroup = detail.targetGroupId || detail.targetNodeId;
                    const groupIndexes = afterItems.map((item, index) => item.parallelGroupId === targetParallelGroup ? index : -1).filter(index => index >= 0);
                    if (detail.dropMode === 'external') {
                        targetGroup = '';
                        targetIndex = groupIndexes.length === 0
                            ? afterItems.length
                            : (detail.before ? groupIndexes[0] : groupIndexes[groupIndexes.length - 1] + 1);
                    } else {
                        targetGroup = targetParallelGroup;
                        targetIndex = groupIndexes.length > 0 ? groupIndexes[groupIndexes.length - 1] + 1 : afterItems.length;
                    }
                } else if (detail.targetKind === 'task') {
                    const targetId = rawId(detail.targetNodeId, 'task-');
                    const targetItem = afterItems.find(item => item.taskId === targetId);
                    targetGroup = targetItem?.parallelGroupId || '';
                    const directIndex = afterItems.findIndex(item => item.taskId === targetId);
                    targetIndex = directIndex < 0 ? afterItems.length : directIndex + (detail.before ? 0 : 1);
                } else if (detail.targetKind === 'stage') {
                    targetGroup = '';
                    targetIndex = afterItems.length;
                }
                sourceItem.parallelGroupId = targetGroup;
                afterItems.splice(targetIndex, 0, sourceItem);
            }

            if (view === 'compensation') {
                assignCompensationTaskAnchors(afterItems);
            }

            if (JSON.stringify(beforeItems) === JSON.stringify(afterItems)) return;
            await applyOrder(afterItems, afterGroups);
            remember({
                label: detail.kind === 'parallelgroup' ? 'parallel group reorder' : 'task reorder',
                undo: async () => { await applyOrder(beforeItems, beforeGroups); await refreshRoadmap(view); },
                redo: async () => { await applyOrder(afterItems, afterGroups); await refreshRoadmap(view); }
            });
            await refreshRoadmap(view);
        } catch (error) {
            notify(error.message || 'The roadmap order could not be changed.', 'danger');
        }
    }

    const activeDesignerView = () => document.querySelector('[data-roadmap-view-panel="compensation"]:not([hidden])')
        ? 'compensation'
        : 'forward';
    const draftKey = prefix => `${prefix.replace(/-/g, '_')}_${Date.now().toString(36).slice(-7)}`;
    const createStageAndEdit = async (view, root = null, afterStageId = '', beforeStageId = '') => {
        const key = draftKey(view === 'compensation' ? 'recovery-stage' : 'stage');
        const stageNodes = root ? orderedNodes(root, 'stage') : [];
        const beforeIndex = beforeStageId
            ? stageNodes.findIndex(node => nodeId(node) === beforeStageId)
            : -1;
        const insertBeforeForwardStageId = view === 'compensation' && root
            ? beforeIndex >= 0
                ? stageNodes.slice(beforeIndex).map(node => forwardAnchor(node, 'stage-')).find(Boolean) || ''
                : nextForwardAnchor(root, 'stage', null, afterStageId, 'stage-')
            : '';
        let id = '';
        const create = async () => {
            const response = view === 'compensation'
                ? await postJson(workspace.dataset.saveCompensationStageUrl, {
                    orchestrationId, versionId, stageId: '', key, name: 'New recovery stage', description: '',
                    insertBeforeForwardStageId, isEnabled: true, hasExecutionCondition: false, conditionExpression: 'true'
                })
                : await postJson(workspace.dataset.saveStageUrl, {
                    versionId, stageId: '', key, name: 'New stage', description: '',
                    isEnabled: true, hasExecutionCondition: false, conditionExpression: 'true'
                });
            id = value(await response.json(), 'id', '');
            if (!id) throw new Error('The new stage identifier was not returned.');
            if (root && (afterStageId || beforeStageId) && view === 'forward') {
                const stageIds = orderedNodes(root, 'stage').map(node => rawId(nodeId(node), 'stage-'));
                const beforeId = rawId(beforeStageId, 'stage-');
                const afterId = rawId(afterStageId, 'stage-');
                const beforePosition = stageIds.indexOf(beforeId);
                const afterPosition = stageIds.indexOf(afterId);
                const insertAt = beforePosition >= 0
                    ? beforePosition
                    : afterPosition >= 0 ? afterPosition + 1 : stageIds.length;
                stageIds.splice(insertAt, 0, id);
                await postJson(workspace.dataset.reorderStagesUrl, { versionId, stageIds });
            }
        };
        const remove = () => view === 'compensation'
            ? postJson(workspace.dataset.deleteCompensationElementUrl, { orchestrationId, versionId, elementType: 'stage', elementId: id })
            : postForm(workspace.dataset.deleteStageUrl, { orchestrationId, versionId, stageId: id });
        try {
            await create();
            remember({
                label: 'new stage',
                undo: async () => { closeEditor(); await remove(); await refreshRoadmap(view); },
                redo: async () => { await create(); await refreshRoadmap(view); }
            });
            await refreshRoadmap(view);
            if (view === 'compensation') await openCompensationElement('stage', id);
            else await openForwardStageEditor(id);
        } catch (error) { notify(error.message || 'The stage could not be created.', 'danger'); }
    };
    const createTriggerAndEdit = async () => {
        const key = draftKey('trigger');
        const model = { ...triggerDefaults, Key: key, EventTopic: `inputs.${key}`, Description: '', IsEnabled: true };
        let id = '';
        const create = async () => {
            const url = new URL(workspace.dataset.saveTriggerUrl, window.location.origin);
            url.searchParams.set('orchestrationId', orchestrationId);
            url.searchParams.set('versionId', versionId);
            const response = await postJson(url, model);
            id = value(await response.json(), 'id', '');
            if (!id) throw new Error('The new trigger identifier was not returned.');
            model.TriggerId = id;
        };
        const remove = () => postForm(workspace.dataset.deleteTriggerUrl, { orchestrationId, versionId, triggerId: id });
        try {
            await create();
            remember({
                label: 'new trigger',
                undo: async () => { closeEditor(); await remove(); model.TriggerId = ''; await refreshRoadmap('forward'); },
                redo: async () => { await create(); await refreshRoadmap('forward'); }
            });
            await refreshRoadmap('forward');
            await openForwardTriggerEditor(id);
        } catch (error) { notify(error.message || 'The trigger could not be created.', 'danger'); }
    };
    let creatingTask = false;
    const createTaskAndEdit = async (view, stageId, root = null, afterNodeId = '', parallelGroupId = '', beforeNodeId = '') => {
        if (creatingTask) return;
        if (!window.OrchestratorMessages?.showBusy) {
            notify('Task creation is unavailable. Reload the page and try again.', 'danger');
            return;
        }
        let closeBusy;
        const key = draftKey(view === 'compensation' ? 'recovery-task' : 'task');
        const insertBeforeForwardTaskId = view === 'compensation' && root
            ? nextForwardAnchor(root, 'task', `stage-${stageId}`, afterNodeId, 'task-')
            : '';
        let id = '';
        const create = async () => {
            if (view === 'compensation') {
                const response = await postJson(workspace.dataset.saveCompensationTaskUrl, {
                    orchestrationId, versionId, stageId, taskId: '', key, name: 'New recovery task', notes: '',
                    taskKind: 'Messaging', dispatchType: 'FireAndForget', topic: `recovery.${key}`, messagingVersion: '1.0.0',
                    parallelGroupId, insertBeforeForwardTaskId, onErrorPolicy: 'Stop', isEnabled: true,
                    relations: [], activationPolicy: 'AnyCompleted'
                });
                id = value(await response.json(), 'id', '');
            } else {
                const stageUrl = workspace.dataset.stagePageTemplate.replace('__stageId__', encodeURIComponent(stageId));
                const fields = {};
                Object.entries({ ...taskDefaults, StageId: stageId, Key: key, Name: 'New task', MessagingTopic: `tasks.${key}`, ParallelGroupId: parallelGroupId })
                    .forEach(([name, fieldValue]) => { fields[`NewTask.${name}`] = fieldValue; });
                fields.taskId = '';
                const response = await postForm(handlerUrl(stageUrl, 'CreateTask'), fields, true);
                id = value(await response.json(), 'id', '');
            }
            if (!id) throw new Error('The new task identifier was not returned.');
            if (root) {
                const tasks = orderedNodes(root, 'task', `stage-${stageId}`)
                    .filter(task => view !== 'compensation' || !isProjectedBackbone(task));
                const items = tasks.map(task => {
                    const data = nodeData(task);
                    return {
                        taskId: rawId(nodeId(task), 'task-'),
                        parallelGroupId: data['Parallel group'] === 'None' ? '' : (data['Parallel group'] || '')
                    };
                });
                let insertAt = items.length;
                if (parallelGroupId) {
                    const groupedIndexes = items.map((item, index) => item.parallelGroupId === parallelGroupId ? index : -1).filter(index => index >= 0);
                    if (beforeNodeId?.startsWith('task-')) {
                        const beforeTaskId = rawId(beforeNodeId, 'task-');
                        const beforeIndex = items.findIndex(item => item.taskId === beforeTaskId && item.parallelGroupId === parallelGroupId);
                        if (beforeIndex >= 0) insertAt = beforeIndex;
                    } else if (afterNodeId?.startsWith('task-')) {
                        const afterTaskId = rawId(afterNodeId, 'task-');
                        const afterIndex = items.findIndex(item => item.taskId === afterTaskId && item.parallelGroupId === parallelGroupId);
                        if (afterIndex >= 0) insertAt = afterIndex + 1;
                        else if (groupedIndexes.length > 0) insertAt = groupedIndexes[groupedIndexes.length - 1] + 1;
                    } else if (groupedIndexes.length > 0) insertAt = groupedIndexes[groupedIndexes.length - 1] + 1;
                } else if (beforeNodeId) {
                    if (beforeNodeId.startsWith('task-')) {
                        const index = items.findIndex(item => item.taskId === rawId(beforeNodeId, 'task-'));
                        if (index >= 0) insertAt = index;
                    } else {
                        const groupId = rawId(beforeNodeId, 'parallel-group-');
                        const groupedIndexes = items.map((item, index) => item.parallelGroupId === groupId ? index : -1).filter(index => index >= 0);
                        if (groupedIndexes.length > 0) insertAt = groupedIndexes[0];
                    }
                } else if (afterNodeId) {
                    if (afterNodeId.startsWith('task-')) {
                        const index = items.findIndex(item => item.taskId === rawId(afterNodeId, 'task-'));
                        if (index >= 0) insertAt = index + 1;
                    } else {
                        const groupId = rawId(afterNodeId, 'parallel-group-');
                        const groupedIndexes = items.map((item, index) => item.parallelGroupId === groupId ? index : -1).filter(index => index >= 0);
                        if (groupedIndexes.length > 0) insertAt = groupedIndexes[groupedIndexes.length - 1] + 1;
                    }
                }
                items.splice(insertAt, 0, { taskId: id, parallelGroupId });
                if (view === 'forward') {
                    const stageUrl = workspace.dataset.stagePageTemplate.replace('__stageId__', encodeURIComponent(stageId));
                    await postJson(handlerUrl(stageUrl, 'ReorderTasks'), { stageId, items });
                } else {
                    const previous = insertAt > 0 ? items[insertAt - 1] : null;
                    const following = items[insertAt + 1] || null;
                    await postJson(workspace.dataset.moveCompensationTaskUrl, {
                        orchestrationId, versionId, taskId: id, targetStageId: stageId,
                        targetTaskId: beforeNodeId ? following?.taskId || '' : previous?.taskId || '', parallelGroupId,
                        insertBeforeForwardTaskId, before: !!beforeNodeId
                    });
                }
            }
        };
        const remove = () => view === 'compensation'
            ? postJson(workspace.dataset.deleteCompensationElementUrl, { orchestrationId, versionId, elementType: 'task', elementId: id })
            : postForm(handlerUrl(roadmapElementUrl('task', stageId), 'DeleteTask'), { orchestrationId, versionId, stageId, taskId: id }, true);
        creatingTask = true;
        try {
            closeBusy = window.OrchestratorMessages.showBusy({
                title: view === 'compensation' ? 'Creating recovery task' : 'Creating task',
                message: 'Please wait while the task is created and its editor is prepared.'
            });
            await create();
            remember({
                label: 'new task',
                undo: async () => { closeEditor(); await remove(); await refreshRoadmap(view); },
                redo: async () => { await create(); await refreshRoadmap(view); }
            });
            await refreshRoadmap(view);
            if (view === 'compensation') await openCompensationElement('task', id, stageId);
            else await openTaskEditor(id, stageId);
        } catch (error) { notify(error.message || 'The task could not be created.', 'danger'); }
        finally {
            try { closeBusy?.(); }
            finally { creatingTask = false; }
        }
    };
    const createParallelGroupAndEdit = async (view, stageId, root = null, afterNodeId = '', beforeNodeId = '') => {
        let groupId = '';
        try {
            if (view === 'compensation') {
                const response = await postJson(workspace.dataset.saveCompensationGroupUrl, {
                    orchestrationId, versionId, stageId, groupId: '', name: 'Parallel group',
                    insertBeforeForwardTaskId: root
                        ? nextForwardAnchor(root, 'task', `stage-${stageId}`, afterNodeId, 'task-')
                        : '',
                    joinPolicy: 'WaitAll', maxParallelAgents: null
                });
                groupId = value(await response.json(), 'id', '');
            } else {
                const stageUrl = workspace.dataset.stagePageTemplate.replace('__stageId__', encodeURIComponent(stageId));
                const blocks = root ? stageFlowBlocks(root, `stage-${stageId}`) : [];
                const beforeIndex = beforeNodeId ? blocks.findIndex(block => block.id === beforeNodeId) : -1;
                const afterIndex = afterNodeId ? blocks.findIndex(block => block.id === afterNodeId) : -1;
                const order = beforeIndex >= 0 ? beforeIndex : afterIndex >= 0 ? afterIndex + 1 : blocks.length;
                const response = await postJson(handlerUrl(stageUrl, 'CreateParallelGroup'), {
                    stageId, name: 'Parallel group', order
                });
                groupId = value(value(await response.json(), 'group', {}), 'id', '');
            }
            if (!groupId) throw new Error('The new parallel group identifier was not returned.');
            await refreshRoadmap(view);
            await openParallelGroupEditor(view, stageId, groupId);
        } catch (error) { notify(error.message || 'The parallel group could not be created.', 'danger'); }
    };
    const editorTool = (icon, label, action, className = '') => {
        const button = el('button', className);
        button.type = 'button';
        button.innerHTML = `<i class="bi ${icon}" aria-hidden="true"></i><span>${label}</span>`;
        button.addEventListener('click', action);
        return button;
    };
    const integrateEditorToolbar = scope => {
        (scope?.matches?.('[data-orchestration-roadmap]') ? [scope] : [...(scope?.querySelectorAll?.('[data-orchestration-roadmap]') || [])]).forEach(root => {
            const host = root.querySelector('[data-roadmap-context-tools]');
            if (!host || host.querySelector('[data-roadmap-editor-tools]')) return;
            const tools = el('div', 'od-roadmap-editor-tools');
            tools.dataset.roadmapEditorTools = '';
            const roadmapToolbar = root.querySelector('.ko-roadmap-toolbar');
            if (canEdit && roadmapToolbar && !roadmapToolbar.querySelector('[data-roadmap-history-tools]')) {
                const history = el('span', 'od-roadmap-history-tools');
                history.dataset.roadmapHistoryTools = '';
                const undo = editorTool('bi-arrow-counterclockwise', '', () => runHistory('undo'));
                undo.dataset.roadmapUndo = '';
                undo.setAttribute('aria-label', 'Undo');
                undo.title = 'Undo';
                const redo = editorTool('bi-arrow-clockwise', '', () => runHistory('redo'));
                redo.dataset.roadmapRedo = '';
                redo.setAttribute('aria-label', 'Redo');
                redo.title = 'Redo';
                history.append(undo, redo);
                roadmapToolbar.prepend(history);
            }
            tools.append(editorTool('bi-sliders', 'Properties', openSettings, 'is-properties'));
            tools.lastElementChild.setAttribute('aria-label', 'Version properties');
            tools.lastElementChild.title = 'Version properties';
            host.append(tools);
        });
        syncHistoryButtons();
    };
    bindDesignerRoadmaps(document);
    integrateEditorToolbar(document);
    const requestedView = new URL(window.location.href).searchParams.get('designView');
    if (requestedView === 'compensation') {
        document.querySelector('[data-roadmap-show-view="compensation"]')?.click();
    }
    document.addEventListener('keydown', event => {
        const editable = event.target instanceof HTMLElement && event.target.matches('input, textarea, select, [contenteditable="true"]');
        if (!editable && (event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'z') {
            event.preventDefault();
            runHistory(event.shiftKey ? 'redo' : 'undo');
            return;
        }
        if (!editable && (event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'y') {
            event.preventDefault();
            runHistory('redo');
            return;
        }
        if (event.key !== 'Escape') return;
        if (editorDrawer && !editorDrawer.hidden) { closeEditor(); return; }
        if (settingsDrawer && !settingsDrawer.hidden) closeSettings();
    });
})();
