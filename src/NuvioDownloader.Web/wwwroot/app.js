window.nuvioUi = {
    setIndeterminate(element, value) {
        if (element) element.indeterminate = value;
    },
    formatLocalTimes(root = document) {
        const formatter = (value, format) => {
            const date = new Date(value);
            if (Number.isNaN(date.getTime())) return null;
            const options = format === "date"
                ? { dateStyle: "medium" }
                : { dateStyle: "short", timeStyle: "short" };
            try {
                const zone = Intl.DateTimeFormat().resolvedOptions().timeZone;
                if (!zone) throw new Error("Browser timezone is unavailable");
                return new Intl.DateTimeFormat(undefined, { ...options, timeZone: zone }).format(date);
            } catch {
                try {
                    return new Intl.DateTimeFormat("en-PH", { ...options, timeZone: "Asia/Manila" }).format(date);
                } catch {
                    const manilaDate = new Date(date.getTime() + 8 * 60 * 60 * 1000);
                    const datePart = `${manilaDate.getUTCFullYear()}-${String(manilaDate.getUTCMonth() + 1).padStart(2, "0")}-${String(manilaDate.getUTCDate()).padStart(2, "0")}`;
                    if (format === "date") return datePart;
                    return `${datePart} ${String(manilaDate.getUTCHours()).padStart(2, "0")}:${String(manilaDate.getUTCMinutes()).padStart(2, "0")} (Manila)`;
                }
            }
        };
        root.querySelectorAll("[data-local-time]").forEach(element => {
            const text = formatter(element.dataset.localTime, element.dataset.localTimeFormat);
            if (text && element.textContent !== text) element.textContent = text;
        });
    }
};

window.nuvioUi.formatLocalTimes();
new MutationObserver(() => window.nuvioUi.formatLocalTimes())
    .observe(document.documentElement, { childList: true, subtree: true });
document.addEventListener("error", event => {
    const image = event.target;
    if (!(image instanceof HTMLImageElement) || !image.dataset.posterFallback || image.dataset.posterFallbackUsed) return;
    image.dataset.posterFallbackUsed = "true";
    image.src = image.dataset.posterFallback;
}, true);
