# Ooki Grader 0.9.29

変更前と変更後の画面、各機能の操作方法を写真付きでまとめました。[変更点と操作方法のPDF](https://github.com/toshizo-link/ookigrader/releases/download/v0.9.29/OokiGrader-0.9.29-Changes-JA.pdf)

## テストひな形

「5年理科予習シリーズ」など、教材ごとのテストタイプを追加・選択できます。作成済みのひな形も、一覧の「基本情報を編集」からタイトルやテストタイプ、巻・回を設定できます。

## 採点結果PDF

合否とミス数を大きく表示し、設問番号の文字化けを修正しました。テストタイプを設定すると、同じ生徒・同じ教材の合否表が付きます。同じ回の再テストは受けた順に並びます。

## 試験データの削除

作成途中のひな形、試しに登録した答案や生徒を削除できます。生徒を削除すると、その生徒の答案も削除されます。削除の確定前に、画面に表示される対象を確認してください。

## ホストPCの更新

1. 採点・取り込み・配信の完了後、[ホストPC更新用ZIP](https://github.com/toshizo-link/ookigrader/releases/download/v0.9.29/OokiGrader-0.9.29-Windows-Host-Update.zip)をダウンロードし、右クリックして「すべて展開」を選びます。
2. 展開したフォルダーの `01-Update-OokiGrader-Host.cmd` を右クリックし、「管理者として実行」を選びます。更新先が0.9.29であることとバックアップの状態を確認して進めてください。
3. `Ooki Grader host update completed successfully.` と表示されたら、いつものURLでOoki Graderを開きます。
