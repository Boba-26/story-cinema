using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace StoryCinema
{
    public sealed partial class Cinema
    {
        private bool watching, showOutcome, filmEnded, subtitles = true;
        private FullScreenMode previousScreenMode;
        private int previousWidth, previousHeight;
        private Vector2 outcomeScroll, lastPointer;
        private float showControlsUntil;
        private GUIStyle subtitlesStyle;

        private T ReadData<T>(bool isPlan) where T : class
        {
            string json = archive.StoryData(story.Id, isPlan);
            return string.IsNullOrEmpty(json) ? null : JsonUtility.FromJson<T>(json);
        }

        private async Task SaveOutcome(LocalGeneration generation, Story current, CancellationToken token)
        {
            status = "Qwen  ·  Последствия событий";
            var result = await generation.Summarize(current, scenes, token);
            token.ThrowIfCancellationRequested();
            archive.SaveStoryData(current.Id, false, JsonUtility.ToJson(result));
            outcome = result;
        }

        private void StartFilm()
        {
            previousScreenMode = Screen.fullScreenMode;
            previousWidth = Screen.width;
            previousHeight = Screen.height;
            Screen.fullScreenMode = FullScreenMode.FullScreenWindow;
            watching = true;
            showControlsUntil = Time.unscaledTime + 3;
            JumpInFilm(1);
        }

        private void LeaveFilm()
        {
            watching = showOutcome = filmEnded = false;
            StopAudio();
            Screen.SetResolution(previousWidth, previousHeight, previousScreenMode);
        }

        private void JumpInFilm(int number)
        {
            showOutcome = filmEnded = false;
            Select(Mathf.Clamp(number, 1, 15));
            Play();
        }

        private void ShowOutcome()
        {
            StopAudio();
            outcomeScroll = Vector2.zero;
            showOutcome = true;
        }

        private void DrawFilm()
        {
            var e = Event.current;
            if (e.type == EventType.KeyDown)
            {
                switch (e.keyCode)
                {
                    case KeyCode.Escape: LeaveFilm(); e.Use(); return;
                    case KeyCode.Space:
                        if (!showOutcome) Play();
                        e.Use();
                        break;
                    case KeyCode.LeftArrow: JumpInFilm(selected - 1); e.Use(); break;
                    case KeyCode.RightArrow: JumpInFilm(selected + 1); e.Use(); break;
                }
            }
            if (e.mousePosition != lastPointer)
            {
                lastPointer = e.mousePosition;
                showControlsUntil = Time.unscaledTime + 3;
            }

            Rect screen = new Rect(0, 0, Screen.width, Screen.height);
            Fill(screen, Color.black);
            if (!showOutcome && picture != null) GUI.DrawTexture(screen, picture, ScaleMode.ScaleToFit);
            float scale = Mathf.Min(Screen.width / 1280f, Screen.height / 760f);
            GUI.matrix = Matrix4x4.TRS(new Vector3((Screen.width - 1280 * scale) / 2, (Screen.height - 760 * scale) / 2),
                Quaternion.identity, new Vector3(scale, scale, 1));
            if (showOutcome) { DrawOutcome(true); return; }

            if (subtitles && Current() != null)
            {
                if (subtitlesStyle == null) subtitlesStyle = new GUIStyle(body) { alignment = TextAnchor.MiddleCenter };
                string line = Current().Text.narration;
                float height = subtitlesStyle.CalcHeight(new GUIContent(line), 980);
                Fill(new Rect(136, 622 - height, 1008, height + 22), new Color(0, 0, 0, 0.82f));
                GUI.Label(new Rect(150, 633 - height, 980, height), line, subtitlesStyle);
            }

            if (!paused && Time.unscaledTime > showControlsUntil) return;
            Fill(new Rect(0, 678, 1280, 82), Background);
            GUI.Label(new Rect(40, 701, 130, 36), $"СЦЕНА {selected:00} / 15", eyebrow);
            if (GUI.Button(new Rect(177, 697, 95, 39), "‹ Назад", button)) JumpInFilm(selected - 1);
            if (GUI.Button(new Rect(283, 697, 150, 39), paused ? "Продолжить" : "Пауза", accentButton)) Play();
            if (GUI.Button(new Rect(445, 697, 99, 39), "Далее ›", button))
            {
                if (selected == 15) { filmEnded = true; ShowOutcome(); }
                else JumpInFilm(selected + 1);
            }
            if (GUI.Button(new Rect(558, 697, 176, 39), subtitles ? "Скрыть субтитры" : "Показать субтитры", button))
                subtitles = !subtitles;
            if (GUI.Button(new Rect(1055, 697, 185, 39), "В студию · Esc", button)) LeaveFilm();
        }

        private void DrawOutcome(bool full)
        {
            float x = full ? 144 : 368, y = full ? 48 : 96, width = full ? 992 : 880, height = full ? 664 : 592;
            Fill(new Rect(x, y, width, height), Panel);
            GUI.Label(new Rect(x + 20, y + 63, width - 40, 28),
                filmEnded ? "ФИЛЬМ ЗАВЕРШЁН  ·  ВЫМЫШЛЕННЫЕ ПОСЛЕДСТВИЯ" : "ВЫМЫШЛЕННЫЕ ПОСЛЕДСТВИЯ", eyebrow);
            GUI.Label(new Rect(x + 20, y + 8, width - 190, 58), "Итоги истории", heading);
            if (GUI.Button(new Rect(x + width - 155, y + 18, 135, 38),
                full ? "В студию · Esc" : "К сценам", button))
            {
                if (full) LeaveFilm();
                else showOutcome = false;
                return;
            }
            if (outcome?.cards == null)
            {
                GUI.Label(new Rect(x + 24, y + 106, width - 48, 85), "Для этой версии истории итоги ещё не рассчитаны.", body);
                GUI.enabled = work == null;
                if (GUI.Button(new Rect(x + 24, y + 201, 222, 38), "Сформировать итоги", accentButton)) Run();
                GUI.enabled = true;
                if (work != null) GUI.Label(new Rect(x + 24, y + 250, width - 48, 64), status, small);
                return;
            }

            const float rowHeight = 206;
            float listWidth = width - 60;
            outcomeScroll = GUI.BeginScrollView(new Rect(x + 20, y + 102, width - 40, height - 126),
                outcomeScroll, new Rect(0, 0, listWidth, outcome.cards.Length * rowHeight));
            var facts = HistoricalFacts.For(story);
            int jump = 0;
            for (int i = 0; i < outcome.cards.Length; i++)
            {
                OutcomeCard card = outcome.cards[i];
                var fact = facts.Find(item => item.Id == card.fact);
                float top = i * rowHeight;
                float half = (listWidth - 42) / 2;
                Fill(new Rect(0, top, listWidth, rowHeight - 8), Background);
                GUI.Label(new Rect(12, top + 8, listWidth - 150, 38), fact?.Title ?? card.title, body);
                if (GUI.Button(new Rect(listWidth - 111, top + 8, 99, 30), $"Сцена {card.scene:00} ›", button))
                    jump = card.scene;
                GUI.Label(new Rect(12, top + 50, half, 22), fact == null ? "В НАЧАЛЕ ФИЛЬМА" : "В РЕАЛЬНОЙ ИСТОРИИ", eyebrow);
                GUI.Label(new Rect(12, top + 73, half, 69), fact?.Text ?? card.before, small);
                if (fact != null && GUI.Button(new Rect(12, top + 126, 130, 26), "Источник · NASA", button))
                    Application.OpenURL(fact.Url);
                GUI.Label(new Rect(27 + half, top + 50, half, 22), "В ФИНАЛЕ ФИЛЬМА", eyebrow);
                GUI.Label(new Rect(27 + half, top + 73, half, 74), card.after, small);
                GUI.Label(new Rect(12, top + 155, listWidth - 24, 39), card.impact, small);
            }
            GUI.EndScrollView();
            if (jump > 0)
            {
                if (full) JumpInFilm(jump);
                else { showOutcome = false; Select(jump); }
            }
        }
    }
}
