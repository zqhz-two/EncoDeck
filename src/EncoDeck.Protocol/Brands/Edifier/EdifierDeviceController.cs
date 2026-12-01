// SPDX-License-Identifier: GPL-3.0-only
// Ported from OppoPodsManager (https://github.com/Zhaoyi-ya/OppoPodsManager), GPL-3.0-or-later.
// Ambient level, button control, game mode, sound effect and power-off timer follow mEDIFIER
// (https://github.com/wh201906/mEDIFIER, 10056b5, MIT, Copyright (c) 2023 Self Not Found) and the
// write-then-read-back flow of Macifier (https://github.com/luanyufei/Macifier, 5479859, MIT,
// Copyright (c) 2024-present Macifier Contributors); MIT notices in THIRD_PARTY_NOTICES.md. BES v2
// XOR payloads, noise slots and TWS models follow HyperEars (https://github.com/silverpoetry/HyperEars,
// 361d279, GPL-3.0-only) and BudsLink (https://github.com/maniacx/BudsLink, ba3160d, GPL-3.0).
// W830NB noise slot, ambient level and scene follow the user recordings in issue #18.
using EncoDeck.Core.Commands;
using EncoDeck.Core.State;
using EncoDeck.Protocol.Oppo;
using EncoDeck.Protocol.Transport;
using Microsoft.Extensions.Logging;

namespace EncoDeck.Protocol.Brands.Edifier;

/// <summary>
/// Controller for EDIFIER headphones and earbuds over SPP or GATT: battery, noise control and the
/// settings each model is known to have. The device has no handshake and few unsolicited
/// notifications, so state is polled. Every optional setting is offered only after the headset
/// answered its query, and every write is confirmed by reading the setting back.
/// </summary>
public sealed class EdifierDeviceController : BrandControllerBase
{
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a BES v2 write waits for its echo. The Atom Max 2.0 echoes within 50–200 ms, but one echo came after
    /// 1.06 s and some never came while the official app on a phone held the headset's other (multipoint) control link.
    /// </summary>
    internal static readonly TimeSpan WriteAckTimeoutV2 = TimeSpan.FromMilliseconds(2500);

    /// <summary>Pause between verification read-backs of a write whose result is not known yet.</summary>
    internal static TimeSpan VerifyRetryDelay { get; set; } = TimeSpan.FromMilliseconds(1500);

    /// <summary>Detail of a write the headset's read-back shows was not applied.</summary>
    public const string NotAppliedDetail = "The headset kept the previous setting.";

    /// <summary>
    /// One exchange with the headset at a time: a write with its verification, or a background refresh. A poll
    /// never interleaves its queries with a pending write's echo and read-back.
    /// </summary>
    private readonly SemaphoreSlim _traffic = new(1, 1);

    /// <summary>The W860NB PRO plays a ~1.9 s voice prompt after a noise change and ignores requests meanwhile (HyperEars).</summary>
    private static readonly TimeSpan PromptRetryDelay = TimeSpan.FromSeconds(2);

    /// <summary>Detail of a scene the headset refused: it sent a <see cref="EdifierConstants.StateNotice"/> instead of the echo and kept its scene.</summary>
    public const string SceneUnavailableDetail = "scene-unavailable";

    /// <summary>
    /// Voice prompts of this model (W830NB, issue #18): after a noise mode, sound effect or scene change the
    /// headset ignores writes until the prompt ends, so these writes wait for it. Settable for tests.
    /// </summary>
    internal EdifierPrompts? Prompts { get; set; }

    /// <summary>When the voice prompt of the last announced change is over (see <see cref="Prompts"/>).</summary>
    private DateTimeOffset _quietUntil;

    /// <summary>One prompted write at a time, so each one sees the prompt of the one before.</summary>
    private readonly SemaphoreSlim _promptGate = new(1, 1);

    /// <summary>Number of <see cref="EdifierConstants.StateNotice"/> frames received.</summary>
    private int _notices;

    private EdifierFrameDecoder _decoder = new();
    private readonly Lock _gate = new();
    private readonly List<(Func<EdifierFrame, bool> Accepts, TaskCompletionSource<EdifierFrame> Waiter)> _waiters = [];
    private readonly CancellationTokenSource _pollStop = new();
    private Task? _pollTask;
    private readonly TaskCompletionSource _deferredSettings = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private EdifierProfile _profile;
    private EdifierFeatures _confirmed;
    private bool _version2;
    private bool _xor;
    private bool _xorKnown;

    /// <summary>Last ambient level the headset reported; plain ambient writes keep it (W830NB).</summary>
    private int _ambientLevel;

    /// <summary>Second <c>0x08</c> byte of the W830NB scene report (06 in every recording), echoed on writes.</summary>
    private byte _sceneExtra = 6;

    public EdifierDeviceController(IDuplexByteChannel channel, ControllerContext context, EdifierProfile? profile = null)
        : base(channel, context)
    {
        _profile = profile ?? new EdifierProfile("edifier", "EDIFIER headphones", "edifier", isGeneric: true);
        _version2 = Spec.Framing != EdifierFraming.V1;
        _xor = Spec.Framing == EdifierFraming.V2Xor;
        _xorKnown = Spec.Framing != EdifierFraming.Negotiate;
        _decoder = new EdifierFrameDecoder(_version2);
        Prompts = Spec.Prompts;
    }

    private EdifierSpec Spec => _profile.Spec;

    private bool IsTws => _profile.IsTws;

    private EdifierProfile CurrentProfile
    {
        get
        {
            EdifierFeatures confirmed;
            lock (_gate) confirmed = _confirmed;
            return _profile.WithConfirmed(confirmed, Context.AllowExperimental());
        }
    }

    private bool Has(EdifierFeatures feature)
    {
        lock (_gate) return _confirmed.HasFlag(feature);
    }

    /// <summary>
    /// Noise control is read only where the dialect is known: v1 headsets, the community-recorded
    /// v2 slots, and unknown TWS only after falling back to v1 (some firmware drops the link on it).
    /// </summary>
    private bool CanQueryNoise => Spec.Anc switch
    {
        EdifierAnc.None => false,
        EdifierAnc.Probe => !_version2,
        _ => true,
    };

    protected override async Task<bool> StartSessionAsync(CancellationToken cancellationToken)
    {
        Store.TryUpdate(DeviceId, s => s with { Profile = CurrentProfile, NoiseControl = IsTws ? null : s.NoiseControl });
        bool battery = await RefreshBatteryAsync(cancellationToken).ConfigureAwait(false);
        if (Spec.Framing == EdifierFraming.Negotiate && !battery)
        {
            // Negotiate with read-only state queries; never send a control to guess a version.
            lock (_gate)
            {
                _version2 = false;
                _xor = false;
                _xorKnown = true;
                _decoder = new EdifierFrameDecoder();
            }
            battery = await RefreshBatteryAsync(cancellationToken).ConfigureAwait(false);
        }
        bool noise = CanQueryNoise && await RefreshNoiseAsync(cancellationToken).ConfigureAwait(false) is not null;
        if (!battery && !noise && Spec.Framing == EdifierFraming.V1)
        {
            battery = await TryBesFramingAsync(cancellationToken).ConfigureAwait(false);
        }
        if (!battery && !noise)
        {
            // An open channel that answers nothing is not speaking this protocol.
            Logger.LogInformation("EDIFIER device answered neither battery nor noise query");
            return false;
        }
        await QuerySettingsAsync(cancellationToken).ConfigureAwait(false);
        _pollTask ??= Task.Run(() => PollAsync(_pollStop.Token), CancellationToken.None);
        return true;
    }

    /// <summary>
    /// A v1 headset that answered nothing may be a later edition on BES v2 framing sold under the
    /// same name (W820NB 三金标版 answers neither v1 query). Only the read-only battery query is sent;
    /// on an answer the session continues with battery alone, because the v1 noise layout and
    /// settings are not known to carry over to v2 firmware.
    /// </summary>
    private async Task<bool> TryBesFramingAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            _profile = _profile.WithSpec(EdifierSpec.BesFallback(Spec));
            _confirmed = EdifierFeatures.None;
            _version2 = true;
            _xor = false;
            _xorKnown = false;
            _decoder = new EdifierFrameDecoder(version2: true);
        }
        if (!await RefreshBatteryAsync(ct).ConfigureAwait(false)) return false;
        bool xor;
        lock (_gate) xor = _xor;
        Logger.LogInformation("EDIFIER headset answered BES v2 framing ({Payloads} payloads); offering battery only", xor ? "XOR" : "plaintext");
        Store.TryUpdate(DeviceId, s => s with { Profile = CurrentProfile, NoiseControl = null });
        return true;
    }

    /// <summary>One read per setting the model is known to have; an answer confirms it for this session.</summary>
    private async Task QuerySettingsAsync(CancellationToken ct)
    {
        var features = Spec.Features;
        if (features.HasFlag(EdifierFeatures.KeyControl)) await QueryAsync(EdifierConstants.QueryKeyControl, [EdifierConstants.KeyControlSlot], ct).ConfigureAwait(false);
        if (features.HasFlag(EdifierFeatures.SoundEffect)) await QueryAsync(EdifierConstants.QuerySoundEffect, [], ct).ConfigureAwait(false);
        if (features.HasFlag(EdifierFeatures.InEarSwitch)) await QueryAsync(EdifierConstants.QueryInEarSwitch, [], ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Game mode and the auto power-off timer are read after the session is ready: a variant that
    /// does not answer them would otherwise hold back battery and noise control for a full request
    /// timeout each. Either setting still appears only once the headset answered for it.
    /// </summary>
    private async Task QueryDeferredSettingsAsync(CancellationToken ct)
    {
        try
        {
            var features = Spec.Features;
            if (features.HasFlag(EdifierFeatures.GameMode) || features.HasFlag(EdifierFeatures.SceneMode)) await QueryAsync(EdifierConstants.QueryGameMode, [], ct).ConfigureAwait(false);
            if (features.HasFlag(EdifierFeatures.PowerOffTimer)) await QueryAsync(EdifierConstants.QueryPowerOffTimer, [], ct).ConfigureAwait(false);
        }
        finally
        {
            _deferredSettings.TrySetResult();
        }
    }

    /// <summary>Completes once the deferred game-mode / power-off reads have been answered or timed out.</summary>
    internal Task DeferredSettingsRead => _deferredSettings.Task;

    private async Task<EdifierFrame?> QueryAsync(byte command, byte[] payload, CancellationToken ct)
    {
        var frame = await RequestAsync(command, payload, ct).ConfigureAwait(false);
        return frame is not null && Apply(frame, StateSource.QueryResponse) ? frame : null;
    }

    protected override void OnReceived(ReadOnlySpan<byte> data)
    {
        IReadOnlyList<EdifierFrame> frames;
        bool version2;
        lock (_gate)
        {
            frames = _decoder.Feed(data);
            version2 = _version2;
        }
        if (frames.Count == 0 && Context.Trace is { } trace)
        {
            // Only the head bytes: enough to tell another framing from a partial frame.
            trace.OnBrandFrame(FrameDirection.Received,
                $"EDIFIER no complete frame in {data.Length} bytes, head {Convert.ToHexString(data[..Math.Min(3, data.Length)])}", Now);
        }
        foreach (var raw in frames)
        {
            Touch();
            var frame = Decrypt(raw);
            TaskCompletionSource<EdifierFrame>? waiter = null;
            lock (_gate)
            {
                int index = _waiters.FindIndex(w => w.Accepts(frame));
                if (index >= 0)
                {
                    waiter = _waiters[index].Waiter;
                    _waiters.RemoveAt(index);
                }
            }
            TraceFrame(FrameDirection.Received, frame.Command, frame.Payload, version2, unsolicited: waiter is null);
            if (waiter is not null)
            {
                waiter.TrySetResult(frame);
            }
            else
            {
                if (frame.Command == EdifierConstants.StateNotice) Interlocked.Increment(ref _notices);
                // Late or unsolicited answer: still apply what it says. On BES v2 the headset also sends the echo of a
                // write made on another link (the official app on a multipoint phone) to this one, and a late echo of
                // our own write is the same news: the headset now has that setting.
                if (!Apply(frame, StateSource.DeviceNotification) && version2 && AsReport(frame) is { } report)
                {
                    Apply(report, StateSource.DeviceNotification);
                }
            }
        }
    }

    /// <summary>
    /// Removes the v2 payload XOR. When the model's dialect is unknown, the first TWS state answer
    /// decides: its leading peer byte is 1–3 in plaintext and 0xA4/0xA7/0xA6 when XORed.
    /// </summary>
    private EdifierFrame Decrypt(EdifierFrame frame)
    {
        lock (_gate)
        {
            if (!_version2) return frame;
            if (!_xorKnown && frame.Command == EdifierConstants.QueryTwsState && frame.Payload is [var peer, ..])
            {
                if (peer is 1 or 2 or 3)
                {
                    _xorKnown = true;
                }
                else if ((peer ^ EdifierConstants.PayloadXor) is 1 or 2 or 3)
                {
                    _xor = _xorKnown = true;
                }
            }
            // A headset's battery answer decides the same way: a percentage never has the top bit
            // set in plaintext and always has it once XORed with 0xA5.
            if (!_xorKnown && !Spec.StateBattery && frame.Command == EdifierConstants.QueryBattery && frame.Payload is [var percent, ..])
            {
                if (percent <= 100)
                {
                    _xorKnown = true;
                }
                else if ((percent ^ EdifierConstants.PayloadXor) <= 100)
                {
                    _xor = _xorKnown = true;
                }
            }
            if (!_xor) return frame;
        }
        byte[] payload = [.. frame.Payload];
        EdifierFrameCodec.Xor(payload);
        return frame with { Payload = payload };
    }

    public override async Task<CommandResult> RefreshAsync(CancellationToken cancellationToken)
    {
        // Waits for a pending write and its verification: their queries and answers never interleave.
        await _traffic.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RefreshCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _traffic.Release();
        }
    }

    private async Task<CommandResult> RefreshCoreAsync(CancellationToken cancellationToken)
    {
        bool battery = await RefreshBatteryAsync(cancellationToken).ConfigureAwait(false);
        bool noise = CanQueryNoise && await RefreshNoiseAsync(cancellationToken).ConfigureAwait(false) is not null;
        if (Has(EdifierFeatures.GameMode) || Has(EdifierFeatures.SceneMode)) await QueryAsync(EdifierConstants.QueryGameMode, [], cancellationToken).ConfigureAwait(false);
        bool noiseExpected = CanQueryNoise && (Spec.StaticNoise && !IsTws || Has(EdifierFeatures.Noise));
        return battery && (noise || !noiseExpected) ? CommandResult.Ok : new CommandResult(CommandStatus.Timeout, "Device did not answer every query.");
    }

    public override async Task<CommandResult> SetNoiseControlAsync(NoiseControlState target, CancellationToken cancellationToken)
    {
        var profile = CurrentProfile;
        if (profile.NoiseControlOptions.Count == 0) return NotSupported("Noise control has not been confirmed by this device.");
        int ambientLevel;
        lock (_gate) ambientLevel = _ambientLevel;
        if (!profile.NoiseControlOptions.Any(o => o.Matches(target))
            || EdifierSettings.EncodeNoise(Spec.Anc, target, Has(EdifierFeatures.AmbientLevel), ambientLevel) is not { } payload)
        {
            return NotSupported($"Noise mode {target.Mode}/{target.LevelId}");
        }
        if (Closed.IsCompleted) return CommandResult.NotConnected;
        return await AfterVoicePromptAsync(p => p.Noise, () => Store.Current.NoiseControl?.Value is not { } shown || AnnouncesNoise(shown, target),
            ct => WriteNoiseAsync(target, payload, ct), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the headset announces going from one noise state to another: a new mode or noise-cancelling
    /// sub-mode does, an ambient level step does not (issue #18: steps 0.5 s apart were all applied).
    /// </summary>
    private static bool AnnouncesNoise(NoiseControlState from, NoiseControlState to) =>
        from.Mode != to.Mode || to.Mode == NoiseControlMode.NoiseCancellation && to.LevelId is not null && from.LevelId != to.LevelId;

    // Writes and refreshes are serialized by _traffic inside ConfirmWriteAsync, after the optimistic value is shown.
    private Task<CommandResult> WriteNoiseAsync(NoiseControlState target, byte[] payload, CancellationToken cancellationToken) =>
        RunCommandAsync(PendingKeys.NoiseControl, null,
            ct => ConfirmWriteAsync(EdifierConstants.SetNoiseMode, payload, EdifierConstants.QueryNoiseMode, [],
                s => s.NoiseControl?.Value is { } actual && EdifierSettings.Satisfies(actual, target), ct),
            cancellationToken, s => s with { NoiseControl = Observed.From(target, Now, StateSource.Optimistic) });

    public override Task<CommandResult> SetToggleAsync(DeviceToggle toggle, bool enabled, CancellationToken cancellationToken)
    {
        byte value = enabled ? (byte)1 : (byte)0;
        return toggle switch
        {
            DeviceToggle.GamingMode when CurrentProfile.Offers(EdifierFeatures.GameMode) => WriteSettingAsync(
                PendingKeys.Toggle(toggle), EdifierConstants.SetGameMode, [value], EdifierConstants.QueryGameMode, [],
                s => s.Toggles.TryGetValue(toggle, out var on) && on.Value == enabled, cancellationToken),
            DeviceToggle.InEarDetection when CurrentProfile.Offers(EdifierFeatures.InEarSwitch) => WriteSettingAsync(
                PendingKeys.Toggle(toggle), EdifierConstants.SetInEarSwitch, [value], EdifierConstants.QueryInEarSwitch, [],
                s => s.Toggles.TryGetValue(toggle, out var on) && on.Value == enabled, cancellationToken),
            _ => Task.FromResult(NotSupported(toggle.ToString())),
        };
    }

    /// <summary>Button control: which noise modes the physical button cycles (one of the official masks).</summary>
    public override Task<CommandResult> SetKeyFunctionAsync(KeyFunction assignment, CancellationToken cancellationToken = default)
    {
        if (!CurrentProfile.Offers(EdifierFeatures.KeyControl)
            || !EdifierSettings.KeyControlSlot.Matches(assignment)
            || !EdifierConstants.KeyControlMasks.Contains(assignment.Function))
        {
            return Task.FromResult(NotSupported("This button setting"));
        }
        byte mask = (byte)assignment.Function;
        return WriteSettingAsync(PendingKeys.KeyFunction, EdifierConstants.SetKeyControl, [EdifierConstants.KeyControlSlot, mask],
            EdifierConstants.QueryKeyControl, [EdifierConstants.KeyControlSlot],
            s => s.KeyFunctions?.Value.Any(k => EdifierSettings.KeyControlSlot.Matches(k) && k.Function == mask) == true, cancellationToken);
    }

    public override Task<CommandResult> SetEqualizerPresetAsync(string presetId, CancellationToken cancellationToken)
    {
        if (!CurrentProfile.Offers(EdifierFeatures.SoundEffect) || !EdifierSettings.TryParsePresetId(presetId, out byte value))
        {
            return Task.FromResult(NotSupported("This equalizer preset"));
        }
        return AfterVoicePromptAsync(p => p.SoundEffect, () => Store.Current.Equalizer?.Value.ActivePresetId != presetId,
            ct => WriteSettingAsync(PendingKeys.Equalizer, EdifierConstants.SetSoundEffect, [value], EdifierConstants.QuerySoundEffect, [],
                s => s.Equalizer?.Value.ActivePresetId == presetId, ct,
                s => s with { Equalizer = Observed.From(new EqualizerState(presetId, value), Now, StateSource.Optimistic) }),
            cancellationToken);
    }

    /// <summary>Id of the power-off timer in <see cref="DeviceState.Options"/> (value in minutes, 0 = off).</summary>
    internal const string PowerOffOption = "edifier-power-off-timer";

    /// <summary>
    /// The power-off timer as a device option: off plus the official durations, and the reported value
    /// when it is not one of them (shown as reported, never offered for writing by the controller).
    /// </summary>
    internal static DeviceOption PowerOffTimerOption(int minutes)
    {
        int[] values = [0, .. EdifierConstants.PowerOffTimerMinutes, .. EdifierConstants.PowerOffTimerMinutes.Contains(minutes) || minutes == 0 ? [] : new[] { minutes }];
        var choices = values.Select(m => m == 0 ? new DeviceOptionChoice(0, "AutoOff_Off")
            : m % 60 == 0 ? new DeviceOptionChoice(m, "PowerOff_Hours", (m / 60).ToString(System.Globalization.CultureInfo.InvariantCulture))
            : new DeviceOptionChoice(m, "PowerOff_Minutes", m.ToString(System.Globalization.CultureInfo.InvariantCulture))).ToArray();
        return new DeviceOption(PowerOffOption, "PowerOff_Timer", minutes, choices, 10) { DescriptionKey = "PowerOff_Timer_Description" };
    }

    private static int? PowerOffMinutes(DeviceState state) =>
        state.Options.TryGetValue(PowerOffOption, out var option) ? option.Value.Value : null;

    /// <summary>
    /// Power-off timer: zero disables it (never a zero-minute set, which powers off at once); other
    /// values must be one of the official choices. Confirmed by reading the timer back.
    /// </summary>
    public override Task<CommandResult> SetOptionAsync(string id, int value, CancellationToken cancellationToken = default)
    {
        if (id == EdifierSettings.SceneOption) return SetSceneAsync(value, cancellationToken);
        if (id != PowerOffOption || !CurrentProfile.Offers(EdifierFeatures.PowerOffTimer)) return Task.FromResult(NotSupported($"Option {id}"));
        int minutes = value;
        if (minutes != 0 && !EdifierConstants.PowerOffTimerMinutes.Contains(minutes)) return Task.FromResult(NotSupported($"A {minutes}-minute timer"));
        return minutes == 0
            ? WriteSettingAsync("power-off-timer", EdifierConstants.DisablePowerOffTimer, [], EdifierConstants.QueryPowerOffTimer, [],
                s => PowerOffMinutes(s) == 0, cancellationToken)
            : WriteSettingAsync("power-off-timer", EdifierConstants.SetPowerOffTimer, [(byte)(minutes >> 8), (byte)minutes], EdifierConstants.QueryPowerOffTimer, [],
                s => PowerOffMinutes(s) == minutes, cancellationToken);
    }

    private static int? SceneValue(DeviceState state) =>
        state.Options.TryGetValue(EdifierSettings.SceneOption, out var option) ? option.Value.Value : null;

    /// <summary>
    /// W830NB scene (music / game / spatial). No write was recorded, so the <c>0x09</c> payload mirrors
    /// the <c>0x08</c> report; confirmed by the W830NB user in issue #18, and still read back on every write.
    /// Waits for the voice prompt of the previous change (<see cref="AfterVoicePromptAsync"/>); a refused scene
    /// is reported as such and not sent again.
    /// </summary>
    private Task<CommandResult> SetSceneAsync(int scene, CancellationToken ct)
    {
        if (!CurrentProfile.Offers(EdifierFeatures.SceneMode)) return Task.FromResult(NotSupported("Scene mode"));
        if (scene is not (EdifierSettings.SceneMusic or EdifierSettings.SceneGame or EdifierSettings.SceneSpatial)) return Task.FromResult(NotSupported($"Scene {scene}"));
        return AfterVoicePromptAsync(p => p.Scene, () => SceneValue(Store.Current) != scene, c => WriteSceneAsync(scene, c), ct);
    }

    private async Task<CommandResult> WriteSceneAsync(int scene, CancellationToken ct)
    {
        byte extra;
        lock (_gate) extra = _sceneExtra;
        int notices = Volatile.Read(ref _notices);
        var result = await WriteSettingAsync("scene-mode", EdifierConstants.SetGameMode, [(byte)scene, extra], EdifierConstants.QueryGameMode, [],
            s => SceneValue(s) == scene, ct,
            s => s with { Options = s.Options.SetItem(EdifierSettings.SceneOption, Observed.From(EdifierSettings.SceneModeOption(scene), Now, StateSource.Optimistic)) })
            .ConfigureAwait(false);
        if (!result.IsSuccess && result.Status != CommandStatus.Cancelled && Volatile.Read(ref _notices) != notices)
        {
            // A notice instead of the echo and the scene unchanged: refused in the current state (spatial audio
            // while streaming LHDC through BlueCaster; it switches on SBC, issue #18). Sending it again would not help.
            result = new CommandResult(CommandStatus.Rejected, SceneUnavailableDetail);
            Store.TryUpdate(DeviceId, s => s with { LastError = new DeviceError(SceneUnavailableDetail, CommandStatus.Rejected, Now) });
            Logger.LogInformation("Command scene-mode -> refused by the headset ({Notice:X2} notice)", EdifierConstants.StateNotice);
        }
        return result;
    }

    /// <summary>
    /// Runs a write the headset may announce with a voice prompt (<see cref="Prompts"/>; just the write on models
    /// without them). It first waits for the prompt of the previous change, made here or with the headset's
    /// button; a write the read-back shows was lost is sent once more after <see cref="PromptRetryDelay"/> (a prompt
    /// this controller did not see), an unverified one never; an applied change holds off the next prompted write until its own prompt is over.
    /// </summary>
    /// <param name="prompt">The length of this kind of prompt.</param>
    /// <param name="changes">Whether the write changes what the headset reports, checked just before it is sent.</param>
    private async Task<CommandResult> AfterVoicePromptAsync(Func<EdifierPrompts, TimeSpan> prompt, Func<bool> changes,
        Func<CancellationToken, Task<CommandResult>> write, CancellationToken ct)
    {
        if (Prompts is not { } prompts) return await write(ct).ConfigureAwait(false);
        try
        {
            await _promptGate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new CommandResult(CommandStatus.Cancelled);
        }
        try
        {
            TimeSpan wait;
            lock (_gate) wait = _quietUntil - Now;
            if (wait > TimeSpan.Zero)
            {
                Logger.LogDebug("Write waits {Wait} ms for the headset's voice prompt", (int)wait.TotalMilliseconds);
                await Task.Delay(wait, Context.Time, ct).ConfigureAwait(false);
            }
            bool announced = changes();
            var result = await write(ct).ConfigureAwait(false);
            // Sent once more only when the read-back showed the headset kept its previous value (the write was lost
            // in a prompt). An unverified write is never repeated: it may have landed.
            if (result.Status == CommandStatus.Timeout && result.Detail == NotAppliedDetail)
            {
                await Task.Delay(PromptRetryDelay, Context.Time, ct).ConfigureAwait(false);
                result = await write(ct).ConfigureAwait(false);
            }
            if (result.IsSuccess && announced) ExpectPrompt(prompt(prompts));
            return result;
        }
        catch (OperationCanceledException)
        {
            return new CommandResult(CommandStatus.Cancelled);
        }
        finally
        {
            _promptGate.Release();
        }
    }

    /// <summary>The headset is announcing a change now: prompted writes wait <paramref name="length"/>.</summary>
    private void ExpectPrompt(TimeSpan length)
    {
        lock (_gate)
        {
            var until = Now + length;
            if (until > _quietUntil) _quietUntil = until;
        }
    }

    /// <summary>Sends a setting under a pending marker (with an optional optimistic value) and verifies it (<see cref="ConfirmWriteAsync"/>).</summary>
    private Task<CommandResult> WriteSettingAsync(string description, byte command, byte[] payload, byte queryCommand, byte[] queryPayload,
        Func<DeviceState, bool> applied, CancellationToken cancellationToken, Func<DeviceState, DeviceState>? optimistic = null) =>
        RunCommandAsync(description, null, ct => ConfirmWriteAsync(command, payload, queryCommand, queryPayload, applied, ct), cancellationToken, optimistic);

    /// <summary>
    /// Sends a write and decides whether it landed, without ever sending it again:
    /// <list type="number">
    /// <item>Wait for the echo (<see cref="WriteAckTimeoutV2"/> on BES v2), or on BES v2 for a state report that already
    /// carries the new value (the frame the headset sends every link after a change).</item>
    /// <item>Read the setting back. An answer with the new value succeeds; an unanswered or old one is read again after
    /// <see cref="VerifyRetryDelay"/> (a headset busy with a voice prompt or with another control link answers late).</item>
    /// <item>Only a read-back still showing the old value fails as not applied. When no read-back is answered, the echo
    /// decides: with it the write is trusted, without it the result is unknown and reported as a timeout.</item>
    /// </list>
    /// The write's own echo is never taken as the new state when a read-back answers.
    /// </summary>
    private async Task<CommandResult> ConfirmWriteAsync(byte command, byte[] payload, byte queryCommand, byte[] queryPayload,
        Func<DeviceState, bool> applied, CancellationToken ct)
    {
        await _traffic.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            bool version2;
            lock (_gate) version2 = _version2;
            var reply = await RequestAsync(command, payload, ct, version2 ? WriteAckTimeoutV2 : RequestTimeout,
                f => f.Command == command && IsEcho(f, payload, version2)
                    || version2 && f.Command == queryCommand && f.Command != command && f.Payload.AsSpan().SequenceEqual(payload)).ConfigureAwait(false);
            bool echoed = reply is not null && reply.Command == command;
            if (reply is not null && !echoed && Apply(reply, StateSource.QueryResponse) && applied(Store.Current)) return CommandResult.Ok;
            if (!echoed) Logger.LogInformation("EDIFIER write {Command:X2} got no echo; verifying by read-back", command);

            bool keptOld = false;
            int attempts = version2 ? 3 : 2;
            for (int i = 0; i < attempts; i++)
            {
                if (i > 0) await Task.Delay(VerifyRetryDelay, Context.Time, ct).ConfigureAwait(false);
                if (await QueryAsync(queryCommand, queryPayload, ct).ConfigureAwait(false) is null) continue;
                if (applied(Store.Current)) return CommandResult.Ok;
                keptOld = true;
            }
            if (keptOld) return new CommandResult(echoed ? CommandStatus.Rejected : CommandStatus.Timeout, NotAppliedDetail);
            if (!echoed) return new CommandResult(CommandStatus.Timeout, "No echo and no read-back.");
            // Echoed but every read-back went unanswered: trust the echo and stop treating the shown value as optimistic,
            // so later reports from the headset (its button, another link) update it.
            Settle();
            return CommandResult.Ok;
        }
        finally
        {
            _traffic.Release();
        }
    }

    /// <summary>
    /// Whether a frame with the write's command is its echo. BES v2 echoes the payload as sent; a same-length frame with
    /// another payload is a late echo of an earlier write or a change made on another link, applied as a report instead.
    /// </summary>
    private static bool IsEcho(EdifierFrame frame, byte[] payload, bool version2) =>
        !version2 || frame.Payload.Length != payload.Length || frame.Payload.AsSpan().SequenceEqual(payload);

    /// <summary>The state report a BES v2 set frame stands for (noise, scene / game mode, sound effect), or null.</summary>
    private static EdifierFrame? AsReport(EdifierFrame frame) => frame.Command switch
    {
        EdifierConstants.SetNoiseMode => frame with { Command = EdifierConstants.QueryNoiseMode },
        EdifierConstants.SetGameMode => frame with { Command = EdifierConstants.QueryGameMode },
        EdifierConstants.SetSoundEffect => frame with { Command = EdifierConstants.QuerySoundEffect },
        _ => null,
    };

    private static StateSource? SceneSource(DeviceState state) =>
        state.Options.TryGetValue(EdifierSettings.SceneOption, out var option) ? option.Source : null;

    /// <summary>Marks the optimistic values of an echoed write as confirmed by the headset.</summary>
    private void Settle()
    {
        var now = Now;
        Store.TryUpdate(DeviceId, s => s with
        {
            NoiseControl = s.NoiseControl is { Source: StateSource.Optimistic } noise ? Observed.From(noise.Value, now, StateSource.CommandConfirmation) : s.NoiseControl,
            Equalizer = s.Equalizer is { Source: StateSource.Optimistic } eq ? Observed.From(eq.Value, now, StateSource.CommandConfirmation) : s.Equalizer,
            Options = s.Options.TryGetValue(EdifierSettings.SceneOption, out var scene) && scene.Source == StateSource.Optimistic
                ? s.Options.SetItem(EdifierSettings.SceneOption, Observed.From(scene.Value, now, StateSource.CommandConfirmation))
                : s.Options,
        });
    }

    private async Task<bool> RefreshBatteryAsync(CancellationToken cancellationToken)
    {
        byte command = Spec.StateBattery || Spec.HeadsetStateBattery ? EdifierConstants.QueryTwsState : EdifierConstants.QueryBattery;
        var frame = await RequestAsync(command, [], cancellationToken).ConfigureAwait(false);
        return frame is not null && Apply(frame, StateSource.QueryResponse);
    }

    /// <summary>Queries the noise mode; returns the parsed state, or null without a valid answer.</summary>
    private async Task<NoiseControlState?> RefreshNoiseAsync(CancellationToken cancellationToken)
    {
        var frame = await RequestAsync(EdifierConstants.QueryNoiseMode, [], cancellationToken).ConfigureAwait(false);
        if (frame is null || !Apply(frame, StateSource.QueryResponse)) return null;
        return Store.Current.NoiseControl?.Value;
    }

    /// <summary>Applies an answer to the store; returns whether it was valid for this model.</summary>
    private bool Apply(EdifierFrame frame, StateSource source)
    {
        var now = Now;
        var p = frame.Payload;
        switch (frame.Command)
        {
            case EdifierConstants.QueryTwsState when Spec.StateBattery && ParseTwsBattery(p, now, source) is { } battery:
                Store.TryUpdate(DeviceId, s => s with { Battery = battery, LastUpdateSource = source });
                return true;
            case EdifierConstants.QueryTwsState when Spec.HeadsetStateBattery && p is [_, _, _, var headsetLevel, ..] && headsetLevel <= 100:
                // Atom Max 2.0: 04 FF FF <percent> FF 00 00; one reading for the whole headset, shown in the Left slot.
                var headset = Observed.From(new BatteryReading(headsetLevel, null), now, source);
                Store.TryUpdate(DeviceId, s => s with { Battery = s.Battery with { Left = headset }, LastUpdateSource = source });
                return true;
            case EdifierConstants.QueryBattery when !Spec.StateBattery && p is [var percent, ..] && percent <= 100:
                // Over-ear/neckband: one reading for the whole headset, shown in the Left slot.
                var reading = Observed.From(new BatteryReading(percent, null), now, source);
                Store.TryUpdate(DeviceId, s => s with { Battery = s.Battery with { Left = reading }, LastUpdateSource = source });
                return true;
            case EdifierConstants.QueryNoiseMode when CanQueryNoise && (Spec.Anc != EdifierAnc.Probe || p.Length is 1 or 2):
                bool ambient = Spec.Features.HasFlag(EdifierFeatures.AmbientLevel) && p.Length >= 2 && EdifierSettings.AmbientLevel(p[1]) is not null;
                if (EdifierSettings.DecodeNoise(Spec.Anc, p, ambient || Has(EdifierFeatures.AmbientLevel)) is not { } noise) return false;
                Confirm(ambient ? EdifierFeatures.Noise | EdifierFeatures.AmbientLevel : EdifierFeatures.Noise);
                // Changed with the headset's button: it is announcing the mode now. The echo of a write made here
                // matches the optimistic state and adds nothing.
                if (source == StateSource.DeviceNotification && Prompts is { } noisePrompts
                    && Store.Current.NoiseControl?.Value is { } shownNoise && AnnouncesNoise(shownNoise, noise))
                {
                    ExpectPrompt(noisePrompts.Noise);
                }
                if (noise.Mode == NoiseControlMode.Transparency && EdifierSettings.TryParseAmbientLevelId(noise.LevelId, out int level))
                {
                    lock (_gate) _ambientLevel = level;
                }
                Store.TryUpdate(DeviceId, s => s.NoiseControl?.Source == StateSource.Optimistic && source == StateSource.DeviceNotification
                    ? s
                    : s with { NoiseControl = Observed.From(noise, now, source), LastUpdateSource = source });
                return true;
            case EdifierConstants.QueryGameMode when Spec.Features.HasFlag(EdifierFeatures.GameMode) && p is [var game] && game <= 1:
                Confirm(EdifierFeatures.GameMode);
                Store.TryUpdate(DeviceId, s => s with { Toggles = s.Toggles.SetItem(DeviceToggle.GamingMode, Observed.From(game == 1, now, source)), LastUpdateSource = source });
                return true;
            case EdifierConstants.QueryGameMode when Spec.Features.HasFlag(EdifierFeatures.SceneMode) && p is [var scene, var extra] && scene <= EdifierSettings.SceneSpatial:
                lock (_gate) _sceneExtra = extra;
                // Changed with the headset's button: it is announcing the scene now (see Prompts).
                if (source == StateSource.DeviceNotification && Prompts is { } scenePrompts && SceneValue(Store.Current) is { } shown && shown != scene)
                {
                    ExpectPrompt(scenePrompts.Scene);
                }
                Confirm(EdifierFeatures.SceneMode);
                // Like other settings, the scene is offered only after a valid device report.
                if (CurrentProfile.Offers(EdifierFeatures.SceneMode))
                {
                    Store.TryUpdate(DeviceId, s => source == StateSource.DeviceNotification && SceneSource(s) == StateSource.Optimistic ? s : s with { Options = s.Options.SetItem(EdifierSettings.SceneOption, Observed.From(EdifierSettings.SceneModeOption(scene), now, source)), LastUpdateSource = source });
                }
                return true;
            case EdifierConstants.QueryInEarSwitch when Spec.Features.HasFlag(EdifierFeatures.InEarSwitch) && p is [var inEar] && inEar <= 1:
                Confirm(EdifierFeatures.InEarSwitch);
                Store.TryUpdate(DeviceId, s => s with { Toggles = s.Toggles.SetItem(DeviceToggle.InEarDetection, Observed.From(inEar == 1, now, source)), LastUpdateSource = source });
                return true;
            case EdifierConstants.QueryKeyControl when Spec.Features.HasFlag(EdifierFeatures.KeyControl) && p is [EdifierConstants.KeyControlSlot, var mask]:
                // Unknown masks are shown as reported and never rewritten.
                Confirm(EdifierFeatures.KeyControl);
                IReadOnlyList<KeyFunction> keys = [new(EarSide.Both, 0, GestureAction.SingleSqueeze, mask)];
                Store.TryUpdate(DeviceId, s => s with { KeyFunctions = Observed.From(keys, now, source), LastUpdateSource = source });
                return true;
            case EdifierConstants.QuerySoundEffect when Spec.Features.HasFlag(EdifierFeatures.SoundEffect) && p is [var effect]:
                Confirm(EdifierFeatures.SoundEffect);
                string? preset = effect <= 3 ? EdifierSettings.PresetId(effect) : null;
                // A write made here is verified by its own read-back; a push meanwhile does not undo its optimistic value.
                Store.TryUpdate(DeviceId, s => source == StateSource.DeviceNotification && s.Equalizer?.Source == StateSource.Optimistic
                    ? s
                    : s with { Equalizer = Observed.From(new EqualizerState(preset, effect), now, source), LastUpdateSource = source });
                return true;
            case EdifierConstants.QueryPowerOffTimer when Spec.Features.HasFlag(EdifierFeatures.PowerOffTimer) && ParsePowerOffTimer(p) is { } minutes:
                Confirm(EdifierFeatures.PowerOffTimer);
                // Shown only where it can be set (an experimental timer stays hidden until opted in).
                if (CurrentProfile.Offers(EdifierFeatures.PowerOffTimer))
                {
                    Store.TryUpdate(DeviceId, s => s with { Options = s.Options.SetItem(PowerOffOption, Observed.From(PowerOffTimerOption(minutes), now, source)), LastUpdateSource = source });
                }
                return true;
            default:
                return false;
        }
    }

    /// <summary>Records a newly answered setting and publishes the profile that offers it.</summary>
    private void Confirm(EdifierFeatures features)
    {
        lock (_gate)
        {
            if ((_confirmed & features) == features) return;
            _confirmed |= features;
        }
        var profile = CurrentProfile;
        Store.TryUpdate(DeviceId, s => s.Profile is null || s.Profile.ModelId == profile.ModelId ? s with { Profile = profile } : s);
    }

    // Edifier Connect 8.5.3 CommandParser.parseDeviceState / parseTWSBattery.
    // 0 means offline, 255 means unavailable. Neither is a zero-percent battery.
    // Peer 1/2 means only left/right is connected; do not keep a stale other-ear reading.
    // Byte 4 = 3 marks the case as offline (HyperEars PR #54); its other values are not used.
    internal static BatteryStatus? ParseTwsBattery(byte[] payload, DateTimeOffset now, StateSource source)
    {
        if (payload.Length < 3 || payload[0] is not (1 or 2 or 3)) return null;
        Observed<BatteryReading>? Read(byte value) => value is >= 1 and <= 100
            ? Observed.From(new BatteryReading(value, null), now, source) : null;
        bool caseOffline = payload.Length >= 5 && payload[4] == 3;
        return new BatteryStatus(
            payload[0] == 2 ? null : Read(payload[1]),
            payload[0] == 1 ? null : Read(payload[2]),
            payload.Length >= 4 && !caseOffline ? Read(payload[3]) : null);
    }

    /// <summary><c>[00]</c> = off; <c>[hi][lo]</c> = minutes (a two-byte zero is also off).</summary>
    internal static int? ParsePowerOffTimer(byte[] payload) => payload switch
    {
        [0] => 0,
        [var hi, var lo] => (hi << 8) | lo,
        _ => null,
    };

    /// <summary>
    /// Sends a request and waits for the frame echoing its command (or the first frame <paramref name="accepts"/>),
    /// or null after <paramref name="timeout"/> (<see cref="RequestTimeout"/> by default).
    /// </summary>
    private async Task<EdifierFrame?> RequestAsync(byte command, byte[] payload, CancellationToken cancellationToken,
        TimeSpan? timeout = null, Func<EdifierFrame, bool>? accepts = null)
    {
        var waiter = new TaskCompletionSource<EdifierFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool version2, xor;
        lock (_gate)
        {
            _waiters.Add((accepts ?? (f => f.Command == command), waiter));
            version2 = _version2;
            xor = _xor;
        }
        try
        {
            byte[] request = version2 ? EdifierFrameCodec.EncodeV2(command, payload, xor: xor) : EdifierFrameCodec.Encode(command, payload);
            TraceFrame(FrameDirection.Sent, command, payload, version2);
            if (!await WriteAsync(request, cancellationToken).ConfigureAwait(false)) return null;
            return await waiter.Task.WaitAsync(timeout ?? RequestTimeout, Context.Time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
        finally
        {
            lock (_gate) _waiters.RemoveAll(w => w.Waiter == waiter);
        }
    }

    /// <summary>Commands whose payloads are levels and settings, never names or addresses.</summary>
    private static readonly HashSet<byte> TracedPayloads =
    [
        EdifierConstants.QueryBattery, EdifierConstants.QueryTwsState, EdifierConstants.QueryNoiseMode, EdifierConstants.SetNoiseMode,
        EdifierConstants.QueryGameMode, EdifierConstants.SetGameMode, EdifierConstants.QueryPowerOffTimer, EdifierConstants.SetPowerOffTimer,
        EdifierConstants.DisablePowerOffTimer, EdifierConstants.QueryKeyControl, EdifierConstants.SetKeyControl,
        EdifierConstants.SetSoundEffect, EdifierConstants.QuerySoundEffect, EdifierConstants.QueryInEarSwitch, EdifierConstants.SetInEarSwitch,
    ];

    /// <summary>
    /// Payloads of other commands up to this length are logged too: too short for a name or a 6-byte
    /// address, long enough for a mode or level a model pushes in an unrecorded command (issue #18).
    /// </summary>
    internal const int TracedShortPayload = 4;

    /// <summary>
    /// Raw protocol log: plaintext (XOR removed) payloads of known commands and of short payloads;
    /// only the length of anything else. Frames nobody waited for are marked unsolicited.
    /// </summary>
    private void TraceFrame(FrameDirection direction, byte command, byte[] payload, bool version2, bool unsolicited = false)
    {
        if (Context.Trace is not { } trace) return;
        string body = TracedPayloads.Contains(command) || payload.Length <= TracedShortPayload
            ? Convert.ToHexString(payload)
            : $"<{payload.Length} bytes>";
        trace.OnBrandFrame(direction, $"EDIFIER {(version2 ? "v2" : "v1")} {command:X2} {body}{(unsolicited ? " unsolicited" : string.Empty)}", Now);
    }

    /// <summary>How often the shown settings are re-read while a window shows them (<see cref="UiAttention"/>).</summary>
    internal static TimeSpan WatchInterval { get; set; } = TimeSpan.FromSeconds(4);

    /// <summary>Where the app reports whether its windows show device state; settable for tests.</summary>
    internal UiAttention Attention { get; set; } = UiAttention.Shared;

    /// <summary>
    /// Full refresh every <see cref="PollInterval"/>; while a window shows the device, also a light read of the shown
    /// settings every <see cref="WatchInterval"/> and on activation. A headset that does not tell this link about a
    /// change made with its button or from the official app on another multipoint link is caught this way. Every
    /// read waits for a pending write (<see cref="_traffic"/>) and is skipped while one is marked pending.
    /// </summary>
    private async Task PollAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _traffic.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await QueryDeferredSettingsAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _traffic.Release();
            }
            var nextFull = Now + PollInterval;
            while (!cancellationToken.IsCancellationRequested && !Closed.IsCompleted)
            {
                var wake = Attention.WakeSignal;
                var untilFull = nextFull - Now;
                var wait = Attention.IsWatched && WatchInterval < untilFull ? WatchInterval : untilFull;
                if (wait > TimeSpan.Zero)
                {
                    await Task.WhenAny(Task.Delay(wait, Context.Time, cancellationToken), wake).ConfigureAwait(false);
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (Closed.IsCompleted) break;
                if (Store.Current.PendingCommands.Count > 0) continue;
                if (Now >= nextFull)
                {
                    nextFull = Now + PollInterval;
                    await RefreshAsync(cancellationToken).ConfigureAwait(false);
                }
                else if (Attention.IsWatched || wake.IsCompleted)
                {
                    await RefreshShownSettingsAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "EDIFIER polling stopped");
        }
    }

    /// <summary>Re-reads the noise mode, scene / game mode and sound effect the headset confirmed (no battery).</summary>
    internal async Task RefreshShownSettingsAsync(CancellationToken ct)
    {
        await _traffic.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Store.Current.PendingCommands.Count > 0) return;
            if (CanQueryNoise && Has(EdifierFeatures.Noise)) await RefreshNoiseAsync(ct).ConfigureAwait(false);
            if (Has(EdifierFeatures.GameMode) || Has(EdifierFeatures.SceneMode)) await QueryAsync(EdifierConstants.QueryGameMode, [], ct).ConfigureAwait(false);
            if (Has(EdifierFeatures.SoundEffect)) await QueryAsync(EdifierConstants.QuerySoundEffect, [], ct).ConfigureAwait(false);
        }
        finally
        {
            _traffic.Release();
        }
    }

    protected override async ValueTask DisposeCoreAsync()
    {
        await _pollStop.CancelAsync().ConfigureAwait(false);
        if (_pollTask is { } poll)
        {
            try
            {
                await poll.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
        }
        _pollStop.Dispose();
    }
}
