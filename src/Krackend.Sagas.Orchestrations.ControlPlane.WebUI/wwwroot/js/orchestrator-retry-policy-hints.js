/** Displays a non-blocking zero-retry warning on the existing task and compensation forms. */
(() => {
    const selector = 'input[type="checkbox"][name$=".HasRetryPolicy"], input[type="checkbox"][name$=".HasCompensationRetryPolicy"]';
    document.querySelectorAll(selector).forEach(enabled => {
        const compensation = enabled.name.endsWith('.HasCompensationRetryPolicy');
        const countName = enabled.name.replace(/Has(?:Compensation)?RetryPolicy$/, compensation ? 'CompensationRetryMaxRetries' : 'RetryMaxRetries');
        const retries = enabled.form?.elements.namedItem(countName);
        if (!retries || typeof retries.value !== 'string') return;
        const hint = document.createElement('small');
        hint.className = 'od-item-meta';
        hint.textContent = 'Default: 0 retries after the original attempt.';
        const warning = document.createElement('p');
        warning.className = 'alert alert-warning';
        warning.setAttribute('role', 'status');
        warning.dataset.retryZeroWarning = '';
        warning.textContent = 'Retry is enabled with 0 retries. Only the original attempt will run.';
        retries.insertAdjacentElement('afterend', warning);
        retries.insertAdjacentElement('afterend', hint);
        const refresh = () => { warning.hidden = !enabled.checked || Number(retries.value || 0) !== 0; };
        enabled.addEventListener('change', refresh);
        retries.addEventListener('input', refresh);
        retries.addEventListener('change', refresh);
        enabled.form.addEventListener('reset', () => setTimeout(refresh, 0));
        refresh();
    });
})();
