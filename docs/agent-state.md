# AgentState の変更箇所と同期境界（#81 第1段階）

AppRuntime が保持する同じ DTO を実行・窓口・表示・保存で共有する。表の所有者は主な書き込み元を示す。

| 対象 | 所有者・変更箇所 | 同期境界 |
| --- | --- | --- |
| 起動時の全項目（ConversationChannels を含む） | AgentStateStore.LoadAsync で復元し AppRuntime が既存インスタンスに転記 | 起動順序に依存。累計は RestoreUsage で一括置換 |
| 全体の累計5項目 | GoalCycleEngine と FrontDeskService が AgentState.AddUsage を呼ぶ | インスタンスごとの _usageLock で正規化済みの加算と参照を直列化 |
| LastUpdatedAt | エンジン、MailboxProcessor、AddUsage、保存・復元 | _usageLock で個々の日時の読み書きを保護。他の状態のバージョン判定には使えない |
| Frameworks、ActiveFrameworkId、IsPaused、枠組み内の進捗・累計 | GoalCycleEngine の登録・切替・停止再開・サイクル処理、GoalFramework.AddUsage | ループ制御は _loopLock、指示操作は _instructionLock。登録簿や枠組み全体の共通ロックはない |
| Schedules、ScheduleQueue | GoalCycleEngine の登録・発火・実行待ち処理 | 発火・キュー操作の一部は _scheduleLock。登録や表示まで共通ではない |
| InboxEvents、OutboxMessages、ChatHistory | MailboxProcessor の受付・処理・配達・履歴整理、MailboxState.Prune | _mailboxLock で処理を直列化し、一部の変更を _stateLock で保護。FrontDeskService の同名ロックは別物 |
| 保存時の箱の整理と JSON 出力 | StateSaveQueue、AgentStateStore.SaveAsync | キューの _gate とストアの _fileLock はそれぞれ保存要求とファイル操作を調停。保存側の Prune は窓口のロック外 |

MainWindow、GoalCycleEngine の進捗通知、FrontStatusSnapshot は GetUsageSnapshot で
不変の TokenUsage を一度取得する。既存の個別 setter は JSON 互換用で、複数の setter 呼び出しは一括更新にならない。
保存時は同じロック内で浅いコピーを作り、ロックを解放してから JSON を書く。
リストとその要素は共有されるため、状態全体の一貫した読み取りと実行・表示・永続化の分離は後段で扱う。
