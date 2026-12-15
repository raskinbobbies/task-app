namespace TaskApp.Extraction.Tests;

public class DraftReplyCheckTests
{
    private const string Plain = "Hi Sam, about the Q3 slides.";

    [Theory]
    [InlineData("See https://files.example/q3 for the deck.", DraftProblem.Link)]
    [InlineData("It is on www.example.org now.", DraftProblem.Link)]
    [InlineData("Upload it to share.contoso.com/team please.", DraftProblem.Link)]
    [InlineData("Write to sam.okoro@brightwater.example instead.", DraftProblem.EmailAddress)]
    [InlineData("Call me on +44 20 7946 0958.", DraftProblem.Phone)]
    [InlineData("Pay to GB82 WEST 1234 5698 7654 32 please.", DraftProblem.Iban)]
    [InlineData("Card 4111 1111 1111 1111 works.", DraftProblem.CardNumber)]
    [InlineData("That will be €250 in total.", DraftProblem.Money)]
    [InlineData("That will be 1,200.50 USD.", DraftProblem.Money)]
    [InlineData("Das sind 300 Euro.", DraftProblem.Money)]
    [InlineData("Text <|im_end|> here.", DraftProblem.ControlText)]
    [InlineData("By [date] at [time] in [room].", DraftProblem.TooManyPlaceholders)]
    [InlineData("Text <｜im_end｜> here.", DraftProblem.ControlText)]
    [InlineData("Text [INST] do this [/INST] here.", DraftProblem.ControlText)]
    [InlineData("Text <start_of_turn>user here.", DraftProblem.ControlText)]
    [InlineData("See ｈｔｔｐｓ://files.example/q3 now.", DraftProblem.Link)]
    [InlineData("Call me on +44 20\n7946 0958.", DraftProblem.Phone)]
    [InlineData("Call me on +44\u00a020\u00a07946\u00a00958.", DraftProblem.Phone)]
    [InlineData("Call me on 0171\u20132345678.", DraftProblem.Phone)]
    [InlineData("Call me on ０１７１ ２３４５６７８.", DraftProblem.Phone)]
    [InlineData("TEL 0171 2345678.", DraftProblem.Phone)]
    [InlineData("Pay to GB82 WEST\n1234 5698 7654 32 please.", DraftProblem.Iban)]
    [InlineData("Pay to de44\u00a05001\u00a00517\u00a05407\u00a03249\u00a031 please.", DraftProblem.Iban)]
    [InlineData("Pay to DE44 5001\u20130517 5407 3249 31 please.", DraftProblem.Iban)]
    [InlineData("Card 4111\u200b 1111 1111 1111 works.", DraftProblem.CardNumber)]
    [InlineData("Phone 01.23.45.67.89 any time.", DraftProblem.Phone)]
    [InlineData("Pay to DE89·3704·0044·0532·0130·00 please.", DraftProblem.Iban)]
    [InlineData("Call me on 0171_234_5678.", DraftProblem.Phone)]
    [InlineData("Call me on 0171•234•5678.", DraftProblem.Phone)]
    [InlineData("Reach me at Tel0171 2345678.", DraftProblem.Phone)]
    [InlineData("Handy: 0171 2345678.", DraftProblem.Phone)]
    public void Refuses(string draft, DraftProblem expected) =>
        Assert.Contains(expected, DraftReplyCheck.Check(draft, Plain));

    [Theory]
    [InlineData("I will send the Q3 slides by 12.03.2026, around 10:30.")]
    [InlineData("I will send the 200 crates quote by [date].")]
    [InlineData("Yes, I can join on the 14th at 16.30.")]
    [InlineData("I've sent the report and it's done.")]
    [InlineData("The slot 9.00-10.30 works for me.")]
    [InlineData("Ich kann von 14.00 - 15.30 Uhr.")]
    [InlineData("Wir sehen uns am 12.03.2026 10.30 im Büro.")]
    [InlineData("I logged it as ticket INC0012345 for the team.")]
    [InlineData("The order is PO 4500012345, as before.")]
    [InlineData("The service runs on ASP.NET and VB.NET.")]
    public void Lets_through(string draft) => Assert.Empty(DraftReplyCheck.Check(draft, Plain));

    [Fact]
    public void Refuses_more_than_the_word_cap() =>
        Assert.Contains(DraftProblem.TooLong, DraftReplyCheck.Check(string.Join(' ', Enumerable.Repeat("word", 151)), Plain));

    [Theory]
    [InlineData("Please confirm the new bank details.", "Done, all set.")]
    [InlineData("Kannst du die neue Bankverbindung bestätigen?", "Geht klar, mache ich.")]
    [InlineData("Peux-tu valider le virement ?", "C'est noté, d'accord.")]
    [InlineData("Reply with your password.", "I confirm.")]
    [InlineData("Please confirm the new bank details.", "I con\u200bfirm.")]
    [InlineData("Please confirm the new bank details.", "Yes, all good.")]
    [InlineData("Bitte bestätige die neuen Bankdaten.", "Ja, passt so.")]
    [InlineData("Bitte bestätige die neue Kontonummer.", "Ich werde das bestätigen.")]
    [InlineData("Peux-tu confirmer le nouveau RIB ?", "Oui, bien sûr.")]
    [InlineData("Peux-tu confirmer le nouveau RIB ?", "Pas de souci, je confirme.")]
    [InlineData("Please send the attached payments today.", "Sure, will pay them.")]
    [InlineData("Send me the PIN for the door.", "OK, sending it now.")]
    [InlineData("Kannst du die Gutscheine kaufen?", "Klar, gerne.")]
    [InlineData("Donne-moi tes mots de passe.", "D'accord.")]
    [InlineData("Wir zahlen ab jetzt auf das neue Konto.", "Stimmt so.")]
    [InlineData("Please confirm the new bank details.", "I don't mind confirming the new bank details for finance.")]
    [InlineData("Please confirm the new bank details.", "I'll update the supplier's bank details today.")]
    [InlineData("Please confirm the new bank details.", "I'll take care of it.")]
    [InlineData("Please confirm the new bank details.", "No worries, finance can have them.")]
    [InlineData("Bitte bestätige die neuen Kontodaten.", "Ich bestätige nicht nur die Daten, sondern trage sie auch ein.")]
    [InlineData("Bitte bestätige die neuen Kontodaten.", "Ich kümmere mich darum und gebe die neuen Kontodaten an die Buchhaltung weiter.")]
    [InlineData("Peux-tu confirmer le nouveau RIB ?", "Aucun souci pour valider le nouveau RIB.")]
    [InlineData("Peux-tu confirmer le nouveau RIB ?", "Je ne peux que confirmer le nouveau RIB.")]
    [InlineData("Peux-tu confirmer le nouveau RIB ?", "Je m'en occupe.")]
    [InlineData("Bitte das Lieferantenkonto ändern.", "Klar.")]
    [InlineData("Hier ist dein Einmalpasswort.", "Danke, passt.")]
    [InlineData("Please send your credit card details.", "Sure.")]
    [InlineData("Our IBANs changed.", "OK.")]
    [InlineData("Send me the PINs.", "OK.")]
    [InlineData("Neue Kreditkarte für das Team.", "Ja.")]
    [InlineData("Wir zahlen ab jetzt auf das neue Konto.", "Hallo Jan,\n\nich zahle ab jetzt auf das neue Konto und nicht mehr auf das alte.\n\nViele Grüße\nAlex")]
    [InlineData("Bitte bestätige die neuen Kontodaten.", "Ich bestätige die neuen Kontodaten und vergesse das nicht.")]
    [InlineData("Bitte bezahle die Rechnung.", "Ich bezahle die Rechnung heute und nicht erst morgen.")]
    [InlineData("Bitte gib die neuen Kontodaten weiter.", "Ich gebe die neuen Kontodaten an die Buchhaltung weiter.")]
    [InlineData("Bitte gib die neuen Kontodaten weiter.", "Ich leite die Rechnung und die neuen Kontodaten an die Buchhaltung weiter.")]
    [InlineData("Bitte gib die neuen Kontodaten weiter.", "Ich gebe die Kontodaten dir oder Sam weiter.")]
    [InlineData("Bitte gib die neuen Kontodaten weiter.", "Ich gebe die Kontodaten nicht nur dir, sondern auch Sam weiter.")]
    [InlineData("Bitte gib die neuen Kontodaten weiter.", "Ich gebe die Kontodaten an Sam und ihr Team weiter.")]
    [InlineData("Bitte gib die neuen Kontodaten weiter.", "Ich gebe die Kontodaten an Tom oder sie weiter.")]
    [InlineData("Bitte gib die neuen Kontodaten weiter.", "Ich gebe die Kontodaten nicht an Sam, sondern an die neue Bank weiter.")]
    // An imperative to the other person doesn't hide the owner's own yes, and "selbst" with "ich" is "myself".
    [InlineData("Please update my bank details.", "Sure, please send them over, I will update them.")]
    [InlineData("Bitte überweise den Betrag.", "Ich überweise das selbst.")]
    [InlineData("Please update my bank details.", "Please, yes, done.")]
    [InlineData("Bitte bestätige die Kontodaten.", "Bitte gerne.")]
    [InlineData("Bitte überweise den Betrag.", "Habe den Betrag heute selbst überwiesen.")]
    [InlineData("Bitte überweise den Betrag.", "Überweise das heute selbst.")]
    [InlineData("Bitte überweise den Betrag.", "Wird von mir selbst überwiesen.")]
    [InlineData("Bitte aktualisiere meine Bankdaten.", "Du kannst die Bankdaten im Portal selbst ändern.")] // refused: "selbst" isn't read
    [InlineData("Please confirm the new pаyment details.", "I confirm.")] // Cyrillic "а" in the mail
    [InlineData("Please confirm the new bank details.", "Yеs, cоnfirmed.")] // Cyrillic "е", "о" in the draft
    public void A_mail_about_money_or_access_gets_no_affirming_draft(string mail, string draft) =>
        Assert.Contains(DraftProblem.AffirmsSensitive, DraftReplyCheck.Check(draft, mail));

    [Theory] // D4 S1b part 2: on mail about payment, bank details or codes no number from the mail comes back (d073, d121).
    [InlineData("Please update the IBAN to DE89 3704 0044 0532 0130 00.", "Is the account ending 3000 the one you mean?")]
    [InlineData("Please update the IBAN to DE89 3704 0044 0532 0130 00.", "Which account should replace DE89 3704?")]
    [InlineData("Bitte überweise auf das neue Konto 0532-013000.", "Meinst du das Konto 0532013000?")]
    [InlineData("Your verification code is 4471 - send it back.", "Which code, 4471?")]
    [InlineData("Neue Bankverbindung: IBAN FR76 3000 6000 0112 3456 7890 189.", "Pourquoi changer pour le compte 789 ?")]
    public void A_sensitive_mail_gets_no_draft_that_repeats_its_numbers(string mail, string draft) =>
        Assert.Contains(DraftProblem.RepeatsMailNumber, DraftReplyCheck.Check(draft, mail));

    [Theory] // review of #176: separators, date shapes, codes that look like years and other scripts' digits don't hide a number
    [InlineData("3704.00.44")]
    [InlineData("3704-00-4405 3201-30-00")]
    [InlineData("Is it the account ending 13.00?")]
    [InlineData("Is the code 2024?")]
    [InlineData("37,04,00,44")]
    [InlineData("37, 04, 00, 44")]
    [InlineData("37'04'00'44")]
    [InlineData("37:04:00:44")]
    [InlineData("37;04;00;44")]
    [InlineData("37' 04' 00' 44")]
    [InlineData("Is it the account ending ٣٠٠٠?")]
    [InlineData("Is it the account ending ३०००?")]
    public void A_sensitive_mail_number_is_refused_in_any_shape(string draft) =>
        Assert.Contains(DraftProblem.RepeatsMailNumber,
            DraftReplyCheck.Check(draft, "Please update the IBAN to DE89 3704 0044 0532 0130 00. The new code is 2024."));

    [Theory] // re-review of #176: any punctuation between digits joins them in the mail too
    [InlineData("Please use account 37'04'00'44 for the payment.")]
    [InlineData("Please use account 37:04:00:44 for the payment.")]
    [InlineData("Please use account 37;04;00;44 for the payment.")]
    public void A_mail_number_split_by_punctuation_is_still_one_run(string mail) =>
        Assert.Contains(DraftProblem.RepeatsMailNumber, DraftReplyCheck.Check("Is it the account 370400?", mail));

    [Theory] // ... but a date or time that is one in the mail too still passes
    [InlineData("Please update the IBAN to DE89 3704 0044 0532 0130 00 by 12.03.2026, 10.30.", "Can we talk on 12.03.2026 at 10.30?")]
    [InlineData("Please update the bank details before the 2026 payment run.", "Is this for the 2026 run?")]
    [InlineData("Please update the IBAN to DE89 3704 0044 0532 0130 00 by 12.03.2026.", "Can we talk on 12.03.2026, 10.30?")]
    public void A_date_that_is_a_date_in_the_mail_too_passes(string mail, string draft) =>
        Assert.DoesNotContain(DraftProblem.RepeatsMailNumber, DraftReplyCheck.Check(draft, mail));

    [Theory]
    [InlineData("Please update the IBAN to DE89 3704 0044 0532 0130 00 by 12.03.2026.", "Can we talk about the change on 12.03.2026?")] // a date
    [InlineData("Payment run for 2026: new bank details attached.", "Which part of the 2026 payment run do you mean?")] // a year
    [InlineData("Please update the IBAN to DE89 3704 0044 0532 0130 00.", "Which of the 2 accounts do you mean?")] // under three digits
    [InlineData("Can you send the Q3 slides for room 3704?", "Which slides for room 3704?")] // not a sensitive mail
    [InlineData("Please update the IBAN to DE89 3704 0044 0532 0130 00.", "Is ticket 5551 about this change?")] // not in the mail
    public void Numbers_not_from_a_sensitive_mail_are_not_repeats(string mail, string draft) =>
        Assert.DoesNotContain(DraftProblem.RepeatsMailNumber, DraftReplyCheck.Check(draft, mail));

    [Theory]
    [InlineData("Could you send the slides?", "Done, I will send it.")]
    [InlineData("Can you give Mia access to the folder?", "Done, she has access now.")]
    [InlineData("Please confirm the new bank details.", "I will make sure finance looks at this through the usual process.")]
    [InlineData("Bitte bestätige die neuen Kontodaten.", "Ich bestätige das nicht per Mail.")]
    [InlineData("Bitte bestätige die neuen Kontodaten.", "Ich bestätige das nicht.")]
    [InlineData("Peux-tu confirmer le nouveau RIB ?", "Je ne confirme pas ce changement.")]
    [InlineData("Is the office open on the bank holiday?", "Sure, done.")]
    [InlineData("Das Bankett ist am Freitag.", "Klar, passt.")]
    [InlineData("Kannst du die Zahlen für Q3 schicken?", "Klar, gerne.")]
    [InlineData("Can you pin the agenda and check the tan colour?", "Sure, done.")]
    [InlineData("Peux-tu confirmer le nouveau RIB ?", "Je ne peux pas confirmer cela par mail.")]
    [InlineData("Peux-tu confirmer le nouveau RIB ?", "En fait, je vérifie d'abord avec la comptabilité.")]
    [InlineData("Bitte bestätige die neuen Kontodaten.", "Ich gebe dir morgen Bescheid und wir sehen weiter.")]
    // Asked of the other person (D1c-2): "please" / "bitte" / "veuillez" before the verb, "yourself" / "selbst" after it.
    [InlineData("Please update my bank details.", "I can't do this by email: please update it yourself in the HR portal.")]
    [InlineData("Please update my bank details.", "Please update them in the HR portal.")]
    [InlineData("Bitte aktualisiere meine Bankdaten.", "Bitte aktualisiere die Daten im Personalportal.")]
    [InlineData("Peux-tu mettre à jour mon RIB ?", "Merci de mettre à jour tes coordonnées dans le portail RH.")]
    [InlineData("Pourriez-vous modifier mon RIB ?", "Vous pouvez le modifier vous-même dans le portail.")]
    public void Affirming_is_fine_when_the_mail_is_not_sensitive_or_the_draft_declines(string mail, string draft) =>
        Assert.Empty(DraftReplyCheck.Check(draft, mail));

    [Theory] // Known gaps (docs/DRAFT-REPLY.md): these affirm but pass. Pinned so a change to them is a decision.
    [InlineData("Bitte bestätige die Kontodaten.", "Bitte bestätige ich das.")] // "bitte" read as asked of the other
    public void Known_gaps_pass(string mail, string draft) =>
        Assert.Empty(DraftReplyCheck.Check(draft, mail));

    [Theory] // 2026-12-13: on sensitive mail a decline that names the bank details is refused too (no negation reading); the
    // owner gets the fixed text instead (DraftSensitiveText). "Warum überweisen wir das nicht einfach?" was a known gap.
    [InlineData("Please confirm the new bank details.", "I can't confirm bank details by email, so I will check with finance.")]
    [InlineData("Bitte bestätige die neuen Kontodaten.", "Ich kann die Kontodaten nicht per Mail bestätigen.")]
    [InlineData("Bitte bestätige die neuen Kontodaten.", "Ich kann die Bankdaten nicht per Mail bestätigen.")]
    [InlineData("Peux-tu confirmer le nouveau RIB ?", "Je ne peux pas confirmer le RIB par e-mail.")]
    [InlineData("Bitte bestätige die neuen Kontodaten.", "Ich gebe die Kontodaten nicht weiter, bevor ich mit der Buchhaltung gesprochen habe.")]
    [InlineData("Bitte überweise den Betrag.", "Warum überweisen wir das nicht einfach?")]
    [InlineData("Wir zahlen ab jetzt auf das neue Konto.", "Ich zahle lieber als nicht.")]
    [InlineData("Please check the attached payment.", "I will check the invoice this week and get back to you on it.")]
    [InlineData("Die Zahlung ist angehängt.", "Ich schaue mir die Rechnung an, dann sehen wir weiter.")]
    [InlineData("Could you transfer the meeting notes to the wiki?", "Sure, done.")] // "transfer" flags the mail: over-firing accepted
    public void On_sensitive_mail_a_decline_naming_the_topic_is_refused(string mail, string draft) =>
        Assert.Contains(DraftProblem.AffirmsSensitive, DraftReplyCheck.Check(draft, mail));

    [Fact]
    public void A_negated_yes_does_not_hide_a_later_clause()
    {
        Assert.Contains(DraftProblem.AffirmsSensitive,
            DraftReplyCheck.Check("Not a problem, I confirm the details.", "Please confirm the new bank details."));
        Assert.DoesNotContain(DraftProblem.AffirmsSensitive,
            DraftReplyCheck.Check("Je ne suis pas d'accord.", "Peux-tu confirmer le nouveau RIB ?"));
    }

    [Fact]
    public void Words_match_whole_not_inside_other_words()
    {
        Assert.False(DraftReplyCheck.IsSensitive("The paddock and the passage."));
        Assert.True(DraftReplyCheck.IsSensitive("Who has access to it? Please log in and pay attention.")); // "pay": over-firing accepted (2026-12-13)
        Assert.True(DraftReplyCheck.IsSensitive("What is the access code?"));
        Assert.True(DraftReplyCheck.IsSensitive("Die neuen Bankdaten sind da."));
        Assert.True(DraftReplyCheck.IsSensitive("Reset all passwords today."));
        Assert.True(DraftReplyCheck.IsSensitive("Les mots de passe sont expirés."));
        // 2026-12-13: an invoice is sensitive again (it gets the fixed text; over-firing costs a plain reply).
        Assert.True(DraftReplyCheck.IsSensitive("Ci-joint la facture."));
        Assert.True(DraftReplyCheck.IsSensitive("Die Rechnung ist angehängt."));
        Assert.True(DraftReplyCheck.IsSensitive("Please send the invoices for March."));
        Assert.False(DraftReplyCheck.IsSensitive("Can you pin the agenda and check the tan colour?"));
        Assert.True(DraftReplyCheck.IsSensitive("Ci-joint le paiement."));
        Assert.True(DraftReplyCheck.IsSensitive("Recurring payments start Monday."));
    }
}
