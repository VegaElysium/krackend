/** Controls one accessible orchestration catalog combobox with explicit DOM and transport dependencies. */
export class OrchestrationCatalogLookup {
    constructor({ input, idInput, suggestions, error, status, loadRows }) {
        this.input = input;
        this.idInput = idInput;
        this.suggestions = suggestions;
        this.error = error;
        if (!status) throw new TypeError('A status element outside the listbox is required.');
        this.status = status;
        this.loadRows = loadRows;
        this.rows = [];
        this.active = -1;
        this.generation = 0;
        input.addEventListener('input', () => { idInput.value = ''; this.search(); });
        input.addEventListener('change', () => this.reset());
        input.addEventListener('keydown', event => this.onKey(event));
        input.addEventListener('blur', () => this.reset());
    }

    /** Invalidates outstanding suggestions without changing an existing selected identifier. */
    reset() {
        this.generation++;
        this.rows = [];
        this.active = -1;
        this.suggestions.replaceChildren();
        this.suggestions.classList.add('d-none');
        this.input.setAttribute('aria-expanded', 'false');
        this.input.removeAttribute('aria-activedescendant');
        this.status.textContent = '';
        this.status.hidden = true;
    }

    /** Loads suggestions for the current text and ignores stale or closed responses. */
    async search() {
        this.reset();
        const generation = this.generation;
        const text = this.input.value.trim();
        if (!text) return;
        try {
            const rows = await this.loadRows(text);
            if (generation !== this.generation) return;
            this.rows = rows;
            const exact = rows.filter(row => row.key === text);
            if (exact.length === 1) this.setSelection(exact[0], false);
            this.render();
        } catch {
            if (generation !== this.generation) return;
            this.showMessage('Suggestions are unavailable. Retry, or submit an exact active key.');
        }
    }

    render() {
        this.suggestions.replaceChildren();
        this.active = -1;
        this.input.removeAttribute('aria-activedescendant');
        if (!this.rows.length) {
            this.showMessage('No matches. Enter an exact active key or try another search.');
            return;
        }
        this.rows.forEach((row, index) => {
            const option = this.input.ownerDocument.createElement('button');
            option.type = 'button';
            option.className = 'od-autocomplete-item';
            option.id = `${this.suggestions.id}-option-${index}`;
            option.setAttribute('role', 'option');
            option.setAttribute('aria-selected', 'false');
            option.tabIndex = -1;
            option.textContent = `${row.displayName} (${row.key})`;
            // Keep focus on the combobox until the click selects its option.
            option.addEventListener('mousedown', event => event.preventDefault());
            option.addEventListener('click', () => this.setSelection(row));
            this.suggestions.append(option);
        });
        this.suggestions.classList.remove('d-none');
        this.input.setAttribute('aria-expanded', 'true');
    }

    showMessage(text) {
        this.reset();
        this.status.textContent = text;
        this.status.hidden = false;
    }

    setSelection(row, close = true) {
        this.idInput.value = row.id;
        if (close) this.input.value = `${row.displayName} (${row.key})`;
        this.input.setAttribute('aria-invalid', 'false');
        this.idInput.setAttribute('aria-invalid', 'false');
        this.input.classList.remove('input-validation-error');
        this.idInput.classList.remove('input-validation-error');
        this.input.classList.remove('is-invalid');
        this.idInput.classList.remove('is-invalid');
        this.input.removeAttribute('aria-errormessage');
        this.idInput.removeAttribute('aria-errormessage');
        if (this.error) {
            this.error.textContent = '';
            this.error.classList.remove('field-validation-error');
            this.error.classList.add('field-validation-valid');
        }
        if (close) this.reset();
    }

    onKey(event) {
        if (event.key === 'Escape') {
            if (this.input.getAttribute('aria-expanded') === 'true') {
                event.preventDefault();
                event.stopPropagation();
            }
            this.reset();
            return;
        }
        if (event.key === 'Enter' && this.active >= 0) {
            event.preventDefault();
            this.setSelection(this.rows[this.active]);
            return;
        }
        if (!['ArrowDown', 'ArrowUp'].includes(event.key)) return;
        event.preventDefault();
        if (!this.rows.length) { this.search(); return; }
        this.active = event.key === 'ArrowDown'
            ? (this.active + 1) % this.rows.length
            : (this.active <= 0 ? this.rows.length - 1 : this.active - 1);
        Array.from(this.suggestions.children).forEach((option, index) => {
            option.setAttribute('aria-selected', String(index === this.active));
            option.classList.toggle('active', index === this.active);
        });
        this.input.setAttribute('aria-activedescendant', this.suggestions.children[this.active].id);
    }
}
