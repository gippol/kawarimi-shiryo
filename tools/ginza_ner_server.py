"""GiNZA を kawarimi-shiryo の NER エンジンとして使うためのサーバー（標準入出力の JSON Lines）。

準備:
    python -m pip install -U ginza ja_ginza_electra   # 精度重視（または ja_ginza で軽量）

kawarimi-shiryo の設定（%LOCALAPPDATA%\\kawarimi-shiryo\\settings.json）:
    "NerEngine": "process",
    "NerCommand": "python",
    "NerArguments": "C:\\path\\to\\tools\\ginza_ner_server.py --model ja_ginza_electra"

取り決めは src/KawarimiShiryo.Core/Detection/Ner/ProcessNerEngine.cs のコメントを参照。
このプロセスは外部と通信しない（モデルはインストール済みのものを読むだけ）。
"""
import argparse
import json
import sys


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--model", default="ja_ginza_electra")
    args = parser.parse_args()

    import spacy  # 起動を速く見せるため、引数の確認の後で読み込む

    nlp = spacy.load(args.model)
    labels = list(nlp.get_pipe("ner").labels) if nlp.has_pipe("ner") else []
    write({"name": f"GiNZA（{args.model}）", "labels": labels})

    for line in sys.stdin:
        line = line.strip()
        if not line:
            continue
        try:
            text = json.loads(line)["text"]
            doc = nlp(text)
            spans = [
                {"start": e.start_char, "end": e.end_char, "label": e.label_, "score": 0.9}
                for e in doc.ents
            ]
            write({"spans": spans})
        except Exception as ex:  # 1件の失敗でサーバーを止めない
            write({"error": f"{type(ex).__name__}: {ex}"})


def write(obj: dict) -> None:
    sys.stdout.write(json.dumps(obj, ensure_ascii=False) + "\n")
    sys.stdout.flush()


if __name__ == "__main__":
    main()
