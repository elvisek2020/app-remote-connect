// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (AppleScreenSharing/ARDSessionCore.swift, AppleScreenSharingBackend.swift), upraveno pro RemoteApps.

namespace Rfb.Core.Session;

/// <summary>Časové limity relace. Mění je jen testy a nástroje.</summary>
internal sealed record SessionTuning
{
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Limit pro každý krok navázání: verze, přihlášení, přepnutí na šifrování.</summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan FirstPictureTimeout { get; init; } = TimeSpan.FromSeconds(20);
    /// <summary>Jak dlouho se čeká na rozložení displejů, než se vezme jen velikost obrazu.</summary>
    public TimeSpan LayoutGrace { get; init; } = TimeSpan.FromMilliseconds(1500);

    /// <summary>Asi dvě sekundy po přihlášení Mac klávesy a myš tiše zahazuje. Vstup do té doby čeká a odejde pak v pořadí.</summary>
    public TimeSpan InputSettlingTime { get; init; } = TimeSpan.FromMilliseconds(2600);

    /// <summary>Mac se ozve každých 2,1 s, i když se nic neděje. Po takhle dlouhém tichu je spojení pryč.</summary>
    public TimeSpan ControlSilenceLimit { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>Kolik času dostane při zavírání to, co ještě neodešlo.</summary>
    public TimeSpan CloseDrainLimit { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan ClipboardFetchLimit { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Kdy po posledním pohybu, puštění tlačítka nebo posunu se stojící kurzor pošťouchne, aby Mac poslal jeho nový tvar.
    /// První je pro změnu hned, další pro to, co trvá (načítaná stránka). Poslední se vejde do dvou sekund, po které Mac
    /// naše pohyby zahazuje, když někdo hýbe jeho vlastní myší; pozdější by kurzor přetáhl zpátky.
    /// </summary>
    public IReadOnlyList<TimeSpan> PointerNudgeDelays { get; init; } =
        [TimeSpan.FromMilliseconds(150), TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(1900)];
    /// <summary>Delší než dvojklik (na Macu 0,5 s): pohyb mezi kliknutími by změnil, co udělají.</summary>
    public TimeSpan PointerNudgeDelayAfterClick { get; init; } = TimeSpan.FromMilliseconds(600);

    /// <summary>Bezeztrátový obraz od začátku. Jinak na něj relace přejde, až když nejde dekódovat Adaptive.</summary>
    public bool StartsInFullQuality { get; init; }
}
