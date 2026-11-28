using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiChatApp.Migrations
{
    /// <summary>
    /// 2026-10-25 Trading / Vocab / Courses / Finance 拆成独立项目（~/ws/paper-trading, vocab-cards, english-courses, portfolio），
    /// 数据已复制到各自的数据库。这里只更新模型快照，故意不 DROP 旧表：
    /// PaperAccounts, PaperPositions, PaperTrades, PaperSnapshots, PaperDailySummaries, PaperMarketNotes,
    /// VocabCards, Courses, Lessons, UserLessonProgresses, FinancialAssets 原样留在 chat.db 里作为备份。
    /// </summary>
    public partial class SplitOutTradingVocabCoursesFinance : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
