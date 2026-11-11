/* What MatBu adds to the toolkit MatUi (matui.js does tabs, dialogs, confirmations, the check of a form and dependent fields).
   A tab panel that holds an error is shown: after a post the server answered with errors, and when the check of the toolkit stops a submit
   because of a field in a panel that is not open, so a message is never hidden behind another tab. */
(function () {
  'use strict';

  function showPanelOf(element) {
    const panel = element && element.closest('.mat-tabpanel[hidden]');
    if (!panel || !panel.id) return;
    const tab = document.querySelector('[role="tab"][aria-controls="' + CSS.escape(panel.id) + '"]');
    if (tab) tab.click();
  }

  const firstError = document.querySelector('.mat-tabpanel .mat-field.is-invalid, .mat-tabpanel .input-validation-error, .mat-tabpanel .mat-error:not(:empty)');
  if (firstError) showPanelOf(firstError);

  document.addEventListener('invalid', event => showPanelOf(event.target), true);
})();
