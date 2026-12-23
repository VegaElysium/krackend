(() => {
    const root = document.querySelector('[data-version-catalog]');
    if (!root) return;
    const grid = root.querySelector('[data-krackend-grid]');
    const gridView = root.querySelector('[data-version-grid]');
    const cardView = root.querySelector('[data-version-cards-view]');
    const gridSearch = grid.querySelector('[data-grid-search]');
    const gridToolbar = grid.querySelector('.z-toolbar');
    const viewControls = root.querySelector('.od-catalog-controls');
    const search = root.querySelector('[data-version-search]');
    const cards = root.querySelector('[data-version-cards]');
    const empty = root.querySelector('[data-version-empty]');
    const status = root.querySelector('[data-version-status]');
    const more = root.querySelector('[data-version-more]');
    const sentinel = root.querySelector('[data-version-sentinel]');
    const toolbarEnd = document.createElement('div');
    toolbarEnd.className = 'od-catalog-toolbar-end';
    const gridCount = document.createElement('span');
    gridCount.className = 'od-catalog-loaded-count';
    gridCount.setAttribute('aria-live', 'polite');
    toolbarEnd.append(gridCount);
    const cardToolbar = document.createElement('div');
    cardToolbar.className = 'od-catalog-toolbar';
    const records = new Map();
    let page = 0, hasMore = true, generation = 0, request = null, timer, searchPending = false;
    const feedback = window.KrackendCatalogUI.createFeedback({ region: cardView, status, empty, more, label: 'versions',
        progressTemplate: grid.querySelector('[data-grid-loading]'), progressHost: cardView.querySelector('.od-catalog-filters') });
    const make = (tag, className, text) => {
        const node = document.createElement(tag);
        if (className) node.className = className;
        if (text !== undefined && text !== null) node.textContent = text;
        return node;
    };
    const roadmapUrl = id => root.dataset.roadmapUrl.replace('__versionId__', encodeURIComponent(id));
    const propertiesDrawer = document.querySelector('[data-version-catalog-properties]');
    const propertiesBackdrop = document.querySelector('[data-version-catalog-properties-backdrop]');
    const propertiesBody = propertiesDrawer?.querySelector('[data-version-properties-body]');
    const propertiesTitle = propertiesDrawer?.querySelector('[data-version-properties-title]');
    const closeProperties = () => {
        if (propertiesDrawer) propertiesDrawer.hidden = true;
        if (propertiesBackdrop) propertiesBackdrop.hidden = true;
        propertiesBody?.replaceChildren();
    };
    document.querySelectorAll('[data-close-version-catalog-properties]').forEach(button => button.addEventListener('click', closeProperties));
    propertiesBackdrop?.addEventListener('click', closeProperties);
    const versionField = (label, control) => {
        const wrapper = make('label', 'od-element-editor-field'); wrapper.append(document.createTextNode(label), control); return wrapper;
    };
    const openProperties = async item => {
        if (!propertiesDrawer || !propertiesBody) return;
        const propertiesUrl = new URL(root.dataset.versionPropertiesUrl, window.location.origin);
        propertiesUrl.searchParams.set('handler', 'VersionProperties');
        propertiesUrl.searchParams.set('orchestrationId', root.dataset.orchestrationId);
        propertiesUrl.searchParams.set('versionId', item.id);
        const response = await fetch(propertiesUrl, { credentials: 'same-origin', cache: 'no-store' });
        if (!response.ok) throw new Error((await response.text()) || 'The version properties could not be loaded.');
        item = await response.json();
        const editable = item.status === 'Draft';
        propertiesTitle.textContent = item.version || 'Draft';
        const form = make('div', 'od-element-editor-form');
        const identity = make('section', 'od-element-editor-section');
        const identityHeader = document.createElement('header'); const identityCopy = document.createElement('div');
        identityCopy.append(make('h3', '', 'Identity'), make('p', '', 'Version metadata and immutable catalog state.')); identityHeader.append(identityCopy); identity.append(identityHeader);
        const facts = make('dl', 'od-designer-property-list');
        [['Status', item.statusLabel], ['Checksum', item.checksum || 'Pending generation'], ['Created by', item.createdBy || 'Unknown'], ['Updated by', item.updatedBy || 'Not updated'], ['Roadmap', `${item.triggerCount} triggers · ${item.stageCount} stages · ${item.taskCount} tasks`]].forEach(([label, fieldValue]) => {
            const row = document.createElement('div'); row.append(make('dt', '', label), make('dd', '', String(fieldValue))); facts.append(row);
        });
        identity.append(facts); form.append(identity);
        const configuration = make('section', 'od-element-editor-section');
        const configHeader = document.createElement('header'); const configCopy = document.createElement('div');
        configCopy.append(make('h3', '', editable ? 'Draft properties' : 'Version properties'), make('p', '', editable ? 'These values travel with the version.' : 'Deployed versions are read-only.')); configHeader.append(configCopy); configuration.append(configHeader);
        const fields = make('div', 'od-element-editor-grid');
        const label = document.createElement('input'); label.value = item.versionLabel || ''; label.disabled = !editable;
        const description = document.createElement('textarea'); description.value = item.description || ''; description.disabled = !editable;
        const notes = document.createElement('textarea'); notes.value = item.notes || ''; notes.disabled = !editable;
        const maximum = document.createElement('input'); maximum.type = 'number'; maximum.min = '0'; maximum.value = item.maxInstanceDurationSeconds ?? ''; maximum.placeholder = 'Runtime default'; maximum.disabled = !editable;
        const idle = document.createElement('input'); idle.type = 'number'; idle.min = '1'; idle.value = item.idleDurationSeconds ?? ''; idle.placeholder = 'Runtime default'; idle.disabled = !editable;
        const descriptionField = versionField('Description', description); descriptionField.classList.add('is-wide');
        const notesField = versionField('Deployment notes', notes); notesField.classList.add('is-wide');
        const maximumField = versionField('Maximum lifetime (seconds)', maximum);
        const idleField = versionField('Idle window (seconds)', idle);
        const showLifetime = () => maximum.value === '' ? 'Inherits the target Runtime default. Built-in default: 86400 seconds; Runtime configuration may override it.' : Number(maximum.value) === 0 ? 'Effective: expiration disabled (0 seconds).' : `Effective version override: ${maximum.value} seconds.`;
        const showIdle = () => idle.value === '' ? 'Inherits the target Runtime default. Built-in default: 1200 seconds; Runtime configuration may override it.' : `Effective version override: ${idle.value} seconds.`;
        const maximumHint = make('small', 'od-item-meta', showLifetime());
        const idleHint = make('small', 'od-item-meta', showIdle());
        maximum.addEventListener('input', () => { maximumHint.textContent = showLifetime(); });
        idle.addEventListener('input', () => { idleHint.textContent = showIdle(); });
        maximumField.append(maximumHint); idleField.append(idleHint);
        fields.append(versionField('Label', label), maximumField, idleField, descriptionField, notesField);
        configuration.append(fields); form.append(configuration);
        if (editable) {
            const footer = make('footer', 'od-element-editor-footer'); const statusText = make('span', 'od-item-meta', 'Changes apply to this draft only.'); const buttons = document.createElement('div');
            const cancel = make('button', 'z-button z-button-ghost', 'Cancel'); cancel.type = 'button'; cancel.addEventListener('click', closeProperties);
            const save = make('button', 'z-button z-button-primary', 'Save properties'); save.type = 'button';
            save.addEventListener('click', async () => {
                save.disabled = true; statusText.textContent = 'Saving…';
                try {
                    const token = document.querySelector('#version-catalog-token input[name="__RequestVerificationToken"]')?.value;
                    const response = await fetch(root.dataset.propertiesUrl, { method: 'POST', headers: { 'Content-Type': 'application/json', ...(token ? { RequestVerificationToken: token } : {}) }, body: JSON.stringify({ orchestrationId: root.dataset.orchestrationId, versionId: item.id, versionLabel: label.value, description: description.value, notes: notes.value, maxInstanceDurationSeconds: maximum.value === '' ? null : Number(maximum.value), idleDurationSeconds: idle.value === '' ? null : Number(idle.value) }) });
                    if (!response.ok) throw new Error((await response.text()) || 'The properties could not be saved.');
                    closeProperties(); window.location.reload();
                } catch (error) { statusText.textContent = error.message || 'The properties could not be saved.'; save.disabled = false; }
            });
            buttons.append(cancel, save); footer.append(statusText, buttons); form.append(footer);
        }
        propertiesBody.append(form); propertiesDrawer.hidden = false; propertiesBackdrop.hidden = false;
        propertiesDrawer.querySelector('input:not([disabled]), button')?.focus({ preventScroll: true });
    };
    const actionLabels = { RequestDeployment: 'Send to deployment review', RequestDeprecation: 'Request deprecation',
        RequestArchive: 'Request archive', OpenReview: 'Open review', Abandon: 'Abandon draft', ExportVersion: 'Export version' };
    const actions = item => {
        const group = make('div', 'd-flex'); group.dataset.versionActions = '';
        const dropdown = make('div', 'dropdown'); const toggle = make('button', 'z-button z-button-ghost od-icon-action');
        toggle.type = 'button'; toggle.title = 'Version actions'; toggle.setAttribute('aria-label', `Actions for ${item.version}`);
        toggle.setAttribute('data-bs-toggle', 'dropdown'); toggle.setAttribute('aria-expanded', 'false');
        const dots = make('i', 'bi bi-three-dots-vertical'); dots.setAttribute('aria-hidden', 'true'); toggle.append(dots);
        const menu = make('ul', 'dropdown-menu dropdown-menu-end');
        const roadmapEntry = document.createElement('li');
        const link = make('a', 'dropdown-item', 'Open roadmap'); link.href = roadmapUrl(item.id);
        roadmapEntry.append(link); menu.append(roadmapEntry);
        const propertiesEntry = document.createElement('li');
        const propertiesButton = make('button', 'dropdown-item', 'Properties & policies'); propertiesButton.type = 'button';
        propertiesButton.addEventListener('click', async event => {
            event.preventDefault();
            event.stopPropagation();
            propertiesButton.disabled = true;
            try { await openProperties(item); }
            catch (error) { window.OrchestratorMessages?.notify({ title: 'Version properties', message: error.message, type: 'error' }); }
            finally { propertiesButton.disabled = false; }
        });
        propertiesEntry.append(propertiesButton); menu.append(propertiesEntry);
        item.actions.forEach(action => {
            const li = document.createElement('li'); const form = document.createElement('form');
            form.method = 'post'; form.action = action === 'ExportVersion' ? root.dataset.exportUrl : root.dataset.actionUrl;
            const token = document.querySelector('#version-catalog-token input[name="__RequestVerificationToken"]');
            if (token) form.append(token.cloneNode());
            const values = action === 'ExportVersion'
                ? { orchestrationId: root.dataset.orchestrationId, versionId: item.id }
                : { orchestrationId: root.dataset.orchestrationId, versionId: item.id, action };
            Object.entries(values).forEach(([name, value]) => {
                const input = document.createElement('input'); input.type = 'hidden'; input.name = name; input.value = value; form.append(input);
            });
            const button = make('button', `dropdown-item${action === 'Abandon' ? ' text-danger' : ''}`, actionLabels[action] || action);
            button.type = 'submit'; button.formNoValidate = true; form.append(button); li.append(form); menu.append(li);
        });
        dropdown.append(toggle, menu); group.append(dropdown); return group;
    };
    if (gridToolbar) gridToolbar.append(toolbarEnd);
    const filters = cardView.querySelector('.od-catalog-filters');
    if (filters) {
        while (filters.firstChild) cardToolbar.append(filters.firstChild);
        filters.remove();
    }
    cardView.prepend(cardToolbar);
    const placeToolbarEnd = showCards => {
        const target = showCards ? cardToolbar : gridToolbar;
        if (target) target.append(toolbarEnd);
        if (viewControls) toolbarEnd.append(viewControls);
    };
    const setLoadedCount = (loaded, total) => {
        gridCount.textContent = total > loaded
            ? `Showing ${loaded.toLocaleString()} loaded of ${total.toLocaleString()}`
            : total ? `Showing ${loaded.toLocaleString()} of ${total.toLocaleString()}` : 'Showing 0 records';
    };
    const catalogGrid = window.KrackendCatalogGrid.mount(grid, {
        renderCell: (field, item) => field === 'actions' ? actions(item) : null,
        onLoaded: (result, loaded) => { if (!gridView.hidden) setLoadedCount(loaded, Number(result.totalCount ?? 0)); },
        onCellClicked: event => { if (event.data && event.colDef.field !== 'actions' && !event.event.target.closest('button, a, input')) location.href = roadmapUrl(event.data.id); }
    });
    const addCard = item => {
        const card = make('article', 'od-item-card od-version-card');
        const header = make('div', 'od-item-top'); const identity = document.createElement('div');
        header.append(window.KrackendCatalogUI.cardIcon('layers'));
        identity.append(make('h3', 'od-item-title', item.version), make('p', 'od-item-meta', item.versionLabel || ''));
        header.append(identity, actions(item));
        card.append(header, window.KrackendCatalogUI.status(item.statusLabel));
        card.addEventListener('click', event => { if (!event.target.closest('a,button,input,form,.dropdown')) location.href = roadmapUrl(item.id); });
        cards.append(card);
    };
    const load = async reset => {
        if (reset) { clearTimeout(timer); searchPending = false; generation++; request?.abort(); request = null; page = 0; hasMore = true; cards.replaceChildren(); }
        if (searchPending || request || !hasMore) return;
        const current = generation, controller = new AbortController(); request = controller;
        const query = search.value.trim();
        feedback.pending(query);
        try {
            const url = new URL(root.dataset.source, location.href);
            url.searchParams.set('page', String(page + 1)); url.searchParams.set('pageSize', '25'); url.searchParams.set('search', query);
            const response = await fetch(url, { signal: controller.signal }); if (!response.ok) throw new Error();
            const result = await response.json(); if (current !== generation || request !== controller || controller.signal.aborted) return;
            result.items.forEach(addCard); page++; hasMore = result.hasMore; feedback.complete(query, cards.childElementCount);
            more.hidden = !hasMore; if (!cardView.hidden) setLoadedCount(cards.childElementCount, Number(result.totalCount ?? 0));
            if (hasMore && result.items.length) requestAnimationFrame(() => {
                const rect = sentinel.getBoundingClientRect();
                if (current === generation && !cardView.hidden && rect.top <= window.innerHeight + 200 && rect.bottom >= -200) load(false);
            });
        } catch {
            if (current === generation && request === controller && !controller.signal.aborted) { feedback.fail('Versions could not be loaded. Try again.'); more.hidden = false; hasMore = true; }
        } finally { if (request === controller) { request = null; feedback.finish(); } }
    };
    search.addEventListener('input', () => {
        clearTimeout(timer); generation++; request?.abort(); request = null; searchPending = true;
        feedback.pending(search.value); timer = setTimeout(() => load(true), 250);
    });
    more.addEventListener('click', () => load(false));
    if ('IntersectionObserver' in window) new IntersectionObserver(entries => {
        if (!cardView.hidden && entries.some(x => x.isIntersecting)) load(false);
    }, { rootMargin: '200px' }).observe(sentinel);
    const setView = button => {
        const showCards = button.dataset.versionView === 'cards'; gridView.hidden = showCards; cardView.hidden = !showCards;
        placeToolbarEnd(showCards);
        root.querySelectorAll('[data-version-view]').forEach(x => x.setAttribute('aria-pressed', String(x === button)));
        try { localStorage.setItem('krackend-version-view', button.dataset.versionView); } catch { }
        if (showCards) { search.value = gridSearch.value; load(true); }
        else if (gridSearch.value !== search.value) { gridSearch.value = search.value; gridSearch.dispatchEvent(new Event('input', { bubbles: true })); }
    };
    root.querySelectorAll('[data-version-view]').forEach(button => button.addEventListener('click', () => setView(button)));
    placeToolbarEnd(false);
    try { if (localStorage.getItem('krackend-version-view') === 'cards') setView(root.querySelector('[data-version-view="cards"]')); } catch { }
})();
