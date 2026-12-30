// Copyright (C) 2026 Eric Cadow
// SPDX-License-Identifier: GPL-3.0-or-later

const uzzuConfigurationPage = {
    pluginId: "0fefac4e-f8fa-4970-99db-7532f1ca99c0",
    tunerType: "uzzu-tv",
    listingsType: "UzzuListingsProvider",

    async load(view) {
        Dashboard.showLoadingMsg();
        try {
            const config = await ApiClient.getPluginConfiguration(this.pluginId);
            view.querySelector("#Email").value = config.Email || "";
            view.querySelector("#Password").value = config.Password || "";
            view.querySelector("#BaseUrl").value = config.BaseUrl || "https://uzzu.tv/beta/";
            view.querySelector("#CacheHours").value = config.CacheHours || 6;
            view.querySelector("#TunerCount").value = config.TunerCount || 0;
            view.querySelector("#HideUnmappedChannels").value = config.HideUnmappedChannels !== false ? "true" : "false";
        } catch {
            Dashboard.alert("Unable to load Uzzu TV settings.");
        } finally {
            Dashboard.hideLoadingMsg();
        }
    },

    async save(view) {
        const button = view.querySelector("#uzzuConfigForm button[type=submit]");
        if (button?.disabled) return;
        if (button) button.disabled = true;
        const result = view.querySelector("#uzzuSaveResult");
        if (result) result.style.display = "none";
        Dashboard.showLoadingMsg();

        let stage = "save the plugin settings";
        let settingsSaved = false;
        const report = (message, isError) => {
            if (result) {
                result.style.display = "block";
                result.style.color = isError ? "red" : "green";
                result.textContent = message;
            } else {
                Dashboard.alert(message);
            }
        };
        try {
            await ApiClient.updatePluginConfiguration(this.pluginId, {
                Email: view.querySelector("#Email").value.trim(),
                Password: view.querySelector("#Password").value,
                BaseUrl: view.querySelector("#BaseUrl").value.trim(),
                CacheHours: parseInt(view.querySelector("#CacheHours").value, 10) || 6,
                TunerCount: Math.max(0, parseInt(view.querySelector("#TunerCount").value, 10) || 0),
                HideUnmappedChannels: view.querySelector("#HideUnmappedChannels").value !== "false"
            });
            settingsSaved = true;

            stage = "read Live TV configuration";
            const liveTv = await ApiClient.ajax({
                type: "GET",
                url: ApiClient.getUrl("System/Configuration/LiveTv"),
                dataType: "json"
            });
            if (!Array.isArray(liveTv?.TunerHosts) || !Array.isArray(liveTv?.ListingProviders)) {
                throw new Error("Unexpected Live TV configuration");
            }

            stage = "register the tuner";
            const tuner = liveTv.TunerHosts.find(entry => entry.Type?.toLowerCase() === this.tunerType)
                ?? await this.addTuner();
            if (!tuner?.Id) throw new Error("Jellyfin did not return a tuner ID");

            stage = "register the guide provider";
            const guide = liveTv.ListingProviders.find(entry => entry.Type?.toLowerCase() === this.listingsType.toLowerCase());
            if (guide && !guide.Id) throw new Error("Existing guide provider is missing an ID");
            if (!guide || guide.EnableAllTuners !== false || guide.EnabledTuners?.length !== 1 || guide.EnabledTuners[0] !== tuner.Id) {
                await this.saveGuideProvider(tuner.Id, guide);
            }
            report("Uzzu TV settings saved and Live TV configured. Run Refresh Guide to load channels and listings.", false);
        } catch (error) {
            const status = Number.isInteger(error?.status) && error.status >= 400 && error.status <= 599
                ? ` (HTTP ${error.status})` : "";
            report(`${settingsSaved ? "Settings saved. " : ""}Unable to ${stage}${status}. Check the Jellyfin server log and retry Save.`, true);
        } finally {
            if (button) button.disabled = false;
            Dashboard.hideLoadingMsg();
        }
    },

    addTuner() {
        return ApiClient.ajax({
            type: "POST",
            url: ApiClient.getUrl("LiveTv/TunerHosts"),
            data: JSON.stringify({
                Type: this.tunerType,
                DeviceId: "uzzu-tv",
                FriendlyName: "Uzzu TV account",
                Url: "https://uzzu.tv/beta/",
                TunerCount: 0,
                AllowStreamSharing: false,
                EnableStreamLooping: false,
                ReadAtNativeFramerate: false,
                IgnoreDts: true
            }),
            contentType: "application/json",
            dataType: "json"
        });
    },

    saveGuideProvider(tunerId, existing) {
        return ApiClient.ajax({
            type: "POST",
            url: ApiClient.getUrl("LiveTv/ListingProviders", { validateLogin: false, validateListings: false }),
            data: JSON.stringify({
                ...existing,
                Type: this.listingsType,
                EnableAllTuners: false,
                EnabledTuners: [tunerId]
            }),
            contentType: "application/json",
            dataType: "json"
        });
    }
};

export default function (view) {
    uzzuConfigurationPage.load(view);
    view.querySelector("#uzzuConfigForm").addEventListener("submit", function (event) {
        event.preventDefault();
        uzzuConfigurationPage.save(view);
    });
}
