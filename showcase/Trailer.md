# Capture the Asterion trailer

The Editor director stages the surveyor, collectible prisms, terns, waterfall, segmented bridge and animated ring in a temporary preview of **Assets/Asterion.unity**. It uses deterministic frame time and the existing scene art. Captures contain the game world with camera choreography and no interface overlays.

Use the commands under **Asterion → Trailer** or invoke the following methods on a graphics-enabled Unity 6000.6.4f1 Editor with the showcase project selected. Batch rendering needs a graphics device, including when running without an Editor window.

| Entry point | Output under Library/AsterionTrailer |
| --- | --- |
| AsterionTrailer.RenderStills | Five 1920 × 1080 midpoint frames at stills/shot1.jpg through stills/shot5.jpg |
| AsterionTrailer.RenderAll | Five six-second sequences at 30 fps under shot1 through shot5 |
| AsterionTrailer.RenderShot | One sequence selected by ASTERION_TRAILER_SHOT, an integer from 1 through 5 |

Each sequence starts at **0000.jpg** and ends at **0179.jpg**. Repeating a capture replaces those frame files.

1. Skim the hanging river and descend toward the surveyor collecting amber.
2. Look back from the western landing at the gap in the copper crossing.
3. Track the suspended spans rising into place and the surveyor crossing them.
4. Orbit the frost prism, then climb above the landing to reveal the journey home.
5. Follow the surveyor into the plaza as the gate opens.
